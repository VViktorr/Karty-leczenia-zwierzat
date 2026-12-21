using KartyLeczenia;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KartyLeczenia.ReactKL;

internal sealed partial class ReactWindow
{
    private sealed record Receivable(int Id, string Number, string Payer, string Address,
        string? Due, decimal Original, decimal Remaining, bool Late, string? Created, int DaysLate, bool Payable, string IssuedBy, string Ksef);

    private sealed record StatementIssuer(string Name, string Street, string Town, string Nip,
        string Phone, string Mobile, string Email, string Account, string Bank);

    private static string FormatStatementAccount(string raw)
    {
        string n = string.Concat(raw.Where(c => !char.IsWhiteSpace(c) && c != '-'));
        if (n.StartsWith("PL", StringComparison.OrdinalIgnoreCase)) n = n[2..];
        if (n.Length != 26 || !n.All(char.IsAsciiDigit)) return "";
        int remainder = 0;
        foreach (char digit in n[2..] + "2521" + n[..2])
            remainder = (remainder * 10 + digit - '0') % 97;
        return remainder == 1 ? n[..2] + " " + string.Join(" ",
            Enumerable.Range(0, 6).Select(i => n.Substring(2 + i * 4, 4))) : "";
    }

    private static async Task<StatementIssuer> ReadStatementIssuer(SqlConnection db, CancellationToken token)
    {
        // Only project known contact fields. The GT schema varies between versions.
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var schema = new SqlCommand("""
            SELECT OBJECT_NAME(object_id)+'.'+name FROM sys.columns
            WHERE object_id IN (OBJECT_ID('dbo.adr__Ewid'), OBJECT_ID('dbo.pd__Podmiot'),
                                OBJECT_ID('dbo.rb__RachBankowy'), OBJECT_ID('dbo.tel__Ewid'));
            """, db))
        using (var fields = await schema.ExecuteReaderAsync(token))
            while (await fields.ReadAsync(token)) columns.Add(fields.GetString(0));

        bool HasColumn(string table, string column) => columns.Contains(table+"."+column);
        bool hasCompany = HasColumn("pd__Podmiot","pd_Id");
        string Field(string alias, params string[] choices)
        {
            string table = alias switch { "a"=>"adr__Ewid","p"=>"pd__Podmiot",_=>"rb__RachBankowy" };
            if (alias=="p" && !hasCompany) return "N''";
            var parts = choices.Where(c=>HasColumn(table,c))
                .Select(c=>$"NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(500),{alias}.[{c}]))),N'')").ToArray();
            return parts.Length==0 ? "N''" : "COALESCE("+string.Join(",",parts)+",N'')";
        }
        string join = hasCompany ? "LEFT JOIN dbo.pd__Podmiot p ON p.pd_Id=a.adr_IdObiektu" : "";
        // Phone records reference the address, not the company ID used by bank accounts.
        string mobile = new[]{"tel_IdAdresu","tel_Id","tel_Rodzaj","tel_Faks","tel_Numer","tel_Podstawowy","tel_SMS"}
            .All(c=>HasColumn("tel__Ewid",c)) ? """
            (SELECT TOP (1) LTRIM(RTRIM(t.tel_Numer))
             FROM dbo.tel__Ewid t
             WHERE t.tel_IdAdresu=a.adr_Id AND t.tel_Faks=0 AND t.tel_Rodzaj=3
               AND NULLIF(LTRIM(RTRIM(t.tel_Numer)),N'') IS NOT NULL
             ORDER BY t.tel_Podstawowy DESC,t.tel_SMS DESC,t.tel_Id)
            """ : "NULL";
        string firm = $"""
            SELECT TOP (2) {Field("a","adr_NazwaPelna","adr_Nazwa")},a.adr_Adres,a.adr_Kod,
              a.adr_Miejscowosc,a.adr_NIP,a.adr_Telefon,
              COALESCE({mobile},{Field("a","adr_TelefonKomorkowy","adr_Komorka","adr_TelKom")}),
              {Field("p","pd_TelefonKomorkowy","pd_Komorka","pd_TelKom")},
              {Field("p","pd_Email","pd_AdresEmail")},{Field("a","adr_EMail")},a.adr_IdObiektu
            FROM dbo.adr__Ewid a {join} WHERE a.adr_TypAdresu=8;
            """;
        StatementIssuer issuer;
        int ownerId;
        using (var cmd = new SqlCommand(firm,db))
        using (var reader = await cmd.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token)) throw new InvalidOperationException("Brak danych podmiotu w Subiekcie GT.");
            string Get(int i) => Convert.ToString(reader[i])?.Trim() ?? "";
            ownerId = Convert.ToInt32(reader[10]);
            issuer = new(Get(0),Get(1),(Get(2)+" "+Get(3)).Trim(),Get(4),Get(5),
                Get(6).Length>0?Get(6):Get(7),Get(8).Length>0?Get(8):Get(9),"","");
            if (issuer.Name.Length==0 || await reader.ReadAsync(token))
                throw new InvalidOperationException("Nie można jednoznacznie ustalić wystawcy w Subiekcie GT.");
        }
        const string accountsTable = "rb__RachBankowy";
        if (!new[]{"rb_Numer","rb_TypObiektu","rb_IdObiektu","rb_Podstawowy"}.All(c=>HasColumn(accountsTable,c)))
            return issuer;
        string currency = HasColumn(accountsTable,"rb_IdWaluty") ? "r.rb_IdWaluty" :
            HasColumn(accountsTable,"rb_Waluta") ? "r.rb_Waluta" : "";
        string active = HasColumn(accountsTable,"rb_Status") ? "r.rb_Status='N'" :
            HasColumn(accountsTable,"rb_Aktywny") ? "r.rb_Aktywny=1" : "";
        if (currency.Length==0 || active.Length==0) return issuer;
        string exclusions = "";
        foreach (var column in new[]{"rb_RachunekVAT","rb_Wirtualny"})
            if (HasColumn(accountsTable,column)) exclusions += $" AND ISNULL(r.[{column}],0)=0";
        using var bank = new SqlCommand($"""
            SELECT TOP (2) r.rb_Numer,{Field("r","rb_Bank","rb_NazwaBanku","rb_BankNazwa")}
            FROM dbo.rb__RachBankowy r
            WHERE r.rb_TypObiektu=0 AND r.rb_IdObiektu=@owner AND r.rb_Podstawowy=1
              AND {currency}='PLN' AND {active} {exclusions};
            """,db);
        bank.Parameters.Add("@owner",SqlDbType.Int).Value=ownerId;
        using var accounts = await bank.ExecuteReaderAsync(token);
        if (!await accounts.ReadAsync(token)) return issuer;
        string number = FormatStatementAccount(Convert.ToString(accounts[0]) ?? "");
        string name = Convert.ToString(accounts[1])?.Trim() ?? "";
        if (number.Length==0 || await accounts.ReadAsync(token)) return issuer;
        return issuer with {Account=number,Bank=name.Any(char.IsLetter)?name:""};
    }

    // Resolve only the invoice's own number. Scalar lookups cannot duplicate financial rows.
    private static async Task<string> StatementKsefSql(SqlConnection db, CancellationToken token)
    {
        using var cmd = new SqlCommand("""
            SELECT t.name AS TableName, c.name AS NumberColumn, link.name AS DocumentKey
            FROM sys.tables t
            JOIN sys.columns c ON c.object_id=t.object_id
            LEFT JOIN sys.columns link ON link.object_id=t.object_id
             AND t.name NOT IN ('dok__Dokument','nz__Finanse')
             AND (EXISTS (SELECT 1 FROM sys.foreign_key_columns fk
                          WHERE fk.parent_object_id=t.object_id AND fk.parent_column_id=link.column_id
                            AND fk.referenced_object_id=OBJECT_ID('dbo.dok__Dokument')
                            AND COL_NAME(fk.referenced_object_id,fk.referenced_column_id)='dok_Id')
                  OR link.name LIKE '%[_]IdDokumentu' OR link.name LIKE '%[_]IdDokumentAuto')
            WHERE t.schema_id=SCHEMA_ID('dbo') AND c.system_type_id IN (167,175,231,239)
             AND (t.name IN ('dok__Dokument','nz__Finanse') OR link.name IS NOT NULL)
             AND (c.name LIKE '%[_]NumerKSeF' OR c.name LIKE '%[_]NrKSeF'
                  OR c.name LIKE '%[_]KSeFNumer' OR c.name LIKE '%[_]KSeFNr'
                  OR c.name LIKE '%[_]NumerFakturyKSeF'
                  OR (t.name LIKE '%KSeF%' AND (c.name LIKE '%[_]Numer' OR c.name LIKE '%[_]Nr')))
             AND HAS_PERMS_BY_NAME('dbo.'+QUOTENAME(t.name),'OBJECT','SELECT')=1;

            SELECT COL_LENGTH('dbo.nz__Finanse','nzf_IdNumerKSeF'),
                   CASE WHEN HAS_PERMS_BY_NAME('dbo.dok__Dokument','OBJECT','SELECT')=1
                        THEN COL_LENGTH('dbo.dok__Dokument','dok_NumerKSeFId') END
            WHERE HAS_PERMS_BY_NAME('dbo.ksef_NumerKSeF','OBJECT','SELECT')=1
              AND COL_LENGTH('dbo.ksef_NumerKSeF','ksefnr_Id') IS NOT NULL
              AND COL_LENGTH('dbo.ksef_NumerKSeF','ksefnr_NumerKSeF') IS NOT NULL;
            """,db);
        using var reader = await cmd.ExecuteReaderAsync(token);
        var sources = new List<string>();
        static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";
        while (await reader.ReadAsync(token))
        {
            string table=reader.GetString(0);
            string column=Quote(reader.GetString(1));
            if (table=="nz__Finanse")
                sources.Add($"SELECT CONVERT(nvarchar(128),f.{column}) COLLATE DATABASE_DEFAULT AS nr");
            else if (table=="dok__Dokument" || !reader.IsDBNull(2))
            {
                string key=table=="dok__Dokument" ? "[dok_Id]" : Quote(reader.GetString(2));
                sources.Add($"SELECT CONVERT(nvarchar(128),k.{column}) COLLATE DATABASE_DEFAULT AS nr FROM dbo.{Quote(table)} k WHERE k.{key}=f.nzf_IdDokumentAuto");
            }
        }
        // Newer GT versions can store only a reference to the invoice number.
        // Do not follow the collective payment or corrected invoice references.
        if (await reader.NextResultAsync(token) && await reader.ReadAsync(token))
        {
            const string numberSql = """
                SELECT CONVERT(nvarchar(128),n.ksefnr_NumerKSeF) COLLATE DATABASE_DEFAULT AS nr
                FROM dbo.ksef_NumerKSeF n
                """;
            if (!reader.IsDBNull(0))
                sources.Add(numberSql + " WHERE n.ksefnr_Id=f.nzf_IdNumerKSeF");
            if (!reader.IsDBNull(1))
                sources.Add(numberSql + " JOIN dbo.dok__Dokument doc ON doc.dok_NumerKSeFId=n.ksefnr_Id WHERE doc.dok_Id=f.nzf_IdDokumentAuto");
        }
        if (sources.Count==0) return "N''";
        // Never pick an arbitrary number if related records disagree.
        string union=string.Join(" UNION ALL ",sources);
        return $"""
            (SELECT CASE WHEN COUNT(DISTINCT kv.nr)=1 THEN MAX(kv.nr) END
             FROM ({union}) numbers
             CROSS APPLY (VALUES (LTRIM(RTRIM(CONVERT(nvarchar(128),numbers.nr))))) kv(nr)
             WHERE LEN(kv.nr) BETWEEN 32 AND 40 AND kv.nr LIKE '__________-________-%-__'
               AND kv.nr COLLATE Latin1_General_BIN2 NOT LIKE '%[^0-9A-Za-z-]%')
            """;
    }

    private const string Balances = """
        WHERE f.nzf_TypObiektu=1
          AND f.nzf_Typ=@kind
          AND (@status='all' OR (@status='open' AND f.nzf_Wartosc>0)
               OR (@status='paid' AND f.nzf_Wartosc=0)
               OR (@status='partial' AND f.nzf_Wartosc>0 AND f.nzf_Wartosc<f.nzf_WartoscPierwotna))
          AND (@mode='all' OR (@mode='late' AND f.nzf_TerminPlatnosci<@today)
               OR (@mode='today' AND f.nzf_TerminPlatnosci>=@today AND f.nzf_TerminPlatnosci<DATEADD(day,1,@today))
               OR (@mode='future' AND f.nzf_TerminPlatnosci>=DATEADD(day,1,@today))
               OR (@mode='none' AND f.nzf_TerminPlatnosci IS NULL))
          AND (@start IS NULL OR f.nzf_Data>=@start)
          AND (@finish IS NULL OR f.nzf_Data<DATEADD(day,1,@finish))

        """;

    private async Task<object> StatementAsync(ConnectionOptions options, string action,
        JsonElement root, CancellationToken token)
    {
        var today=DateTime.Today;
        int kind=Int(root,"kind") ?? 39;
        string mode=ReadTextField(root,"mode",12), status=ReadTextField(root,"status",12);
        DateTime? ReadDay(string key)
        {
            var value=ReadTextField(root,key,10);
            if(value.Length==0)return null;
            return DateTime.ParseExact(value,"yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture);
        }
        var start=ReadDay("start");
        var finish=ReadDay("finish");
        if(kind is not (39 or 40) || status is not ("open" or "all" or "paid" or "partial")
            || mode is not ("all" or "today" or "late" or "future" or "none") || start>finish)
            throw new ArgumentException("Sprawdź zakres dat i filtry rozrachunków.");
        void Bind(SqlCommand cmd)
        {
            cmd.Parameters.Add("@kind",SqlDbType.Int).Value=kind;
            cmd.Parameters.Add("@mode",SqlDbType.VarChar,12).Value=mode;
            cmd.Parameters.Add("@status",SqlDbType.VarChar,12).Value=status;
            cmd.Parameters.Add("@today",SqlDbType.Date).Value=today;
            cmd.Parameters.Add("@start",SqlDbType.Date).Value=(object?)start ?? DBNull.Value;
            cmd.Parameters.Add("@finish",SqlDbType.Date).Value=(object?)finish ?? DBNull.Value;
        }
        if (action == "statementPayers")
        {
            await using var db = new SqlConnection(options.BuildConnectionString());
            await db.OpenAsync(token);
            using var cmd = new SqlCommand("""
                SELECT k.kh_Id, n.ShortName, k.kh_Symbol,a.adr_Adres,a.adr_Miejscowosc,
                    ISNULL(t.receivable,0),ISNULL(t.payable,0),k.kh_EMail,a.adr_Telefon
                FROM dbo.kh__Kontrahent k
                LEFT JOIN dbo.adr__Ewid a ON a.adr_IdObiektu=k.kh_Id AND a.adr_TypAdresu=1
                CROSS APPLY (VALUES (COALESCE(NULLIF(LTRIM(RTRIM(a.adr_Nazwa)),N''),
                    NULLIF(LTRIM(RTRIM(a.adr_NazwaPelna)),N''),k.kh_Symbol,N''))) n(ShortName)
                LEFT JOIN (
                    SELECT f.nzf_IdObiektu AS party,
                      SUM(CASE WHEN f.nzf_Typ=39 THEN f.nzf_Wartosc ELSE 0 END) AS receivable,
                      SUM(CASE WHEN f.nzf_Typ=40 THEN f.nzf_Wartosc ELSE 0 END) AS payable,
                      MAX(CASE WHEN CHARINDEX(@q,f.nzf_NumerPelny)>0 THEN 1 ELSE 0 END) AS hit

                FROM dbo.nz__Finanse f

                """ + Balances + """
                    GROUP BY f.nzf_IdObiektu
                ) t ON t.party=k.kh_Id
                WHERE (@q=N'' OR CHARINDEX(@q,n.ShortName)>0 OR CHARINDEX(@q,k.kh_Symbol)>0
                       OR CHARINDEX(@q,a.adr_Adres)>0 OR CHARINDEX(@q,a.adr_Miejscowosc)>0 OR t.hit=1)
                  AND (@onlyOpen=0 OR t.party IS NOT NULL)
                ORDER BY n.ShortName,k.kh_Id
                OPTION (RECOMPILE)
                """, db);
            Bind(cmd);
            cmd.Parameters.Add("@onlyOpen",SqlDbType.Bit).Value=Flag(root,"onlyOpen");
            cmd.Parameters.Add("@q", SqlDbType.NVarChar, 100).Value = ReadTextField(root,"query",100).Trim();
            using var reader = await cmd.ExecuteReaderAsync(token);
            var results = new List<object>();
            while (await reader.ReadAsync(token))
                results.Add(new { id = Convert.ToInt32(reader[0]), name = Convert.ToString(reader[1]), symbol = Convert.ToString(reader[2])?.Trim(),
                    address=Convert.ToString(reader[3]), town=Convert.ToString(reader[4]),
                    receivable=Convert.ToDecimal(reader[5]), payable=Convert.ToDecimal(reader[6]), email=Convert.ToString(reader[7]), phone=Convert.ToString(reader[8]) });
            return new { items = results };
        }

        int payer = Int(root,"payerId") ?? 0;
        if(payer<=0) throw new ArgumentException("Wybierz kontrahenta.");
        string payerTown="",payerNip="";
        var recentSigners = new List<string>();
        var rows = new List<Receivable>();
        await using (var db = new SqlConnection(options.BuildConnectionString()))
        {
            await db.OpenAsync(token);
            // Use the issuer printed on the linked document, never the current Windows user.
            using var probe = new SqlCommand("""
                SELECT (CASE WHEN COL_LENGTH('dbo.dok__Dokument','dok_Wystawil') IS NULL THEN 0 ELSE 1 END)
                     + (CASE WHEN COL_LENGTH('dbo.nz__Finanse','nzf_IdDokumentAuto') IS NULL THEN 0 ELSE 2 END);
                """, db);
            int documentFields = Convert.ToInt32(await probe.ExecuteScalarAsync(token));
            bool canReadIssuer = documentFields==3;
            string ksef = documentFields>=2 && kind==39 ? await StatementKsefSql(db,token) : "N''";
            if ((documentFields & 1)!=0 && kind==39)
            {
                using var recent = new SqlCommand("""
                    SELECT TOP (2000) dok_Wystawil FROM dbo.dok__Dokument
                    WHERE dok_Typ=2 ORDER BY dok_Id DESC;
                    """, db);
                using var names = await recent.ExecuteReaderAsync(token);
                while (await names.ReadAsync(token))
                {
                    string value = Convert.ToString(names[0])?.Trim() ?? "";
                    if (value.Length>0) recentSigners.Add(value);
                }
            }
            string issuedBy = canReadIssuer ? "d.dok_Wystawil" : "N''";
            string documentJoin = canReadIssuer
                ? "LEFT JOIN dbo.dok__Dokument d ON d.dok_Id=f.nzf_IdDokumentAuto" : "";
            using var cmd = new SqlCommand($"""
                SELECT TOP (2001) f.nzf_Id,
                    COALESCE(NULLIF(LTRIM(RTRIM(f.nzf_NumerPelny)),N''),NULLIF(f.nzf_Tytulem,N''),N'Bez numeru'),
                    COALESCE(NULLIF(a.adr_NazwaPelna,''),a.adr_Nazwa,''),a.adr_Adres,
                    f.nzf_TerminPlatnosci,f.nzf_WartoscPierwotna,f.nzf_Wartosc,f.nzf_Data,f.nzf_Typ,
                    a.adr_Kod,a.adr_Miejscowosc,a.adr_NIP,{issuedBy},{ksef}

                FROM dbo.nz__Finanse f
                {documentJoin}
                LEFT JOIN dbo.adr__Ewid a ON a.adr_IdObiektu=f.nzf_IdObiektu AND a.adr_TypAdresu=1

                """ + Balances + """
                AND f.nzf_IdObiektu=@payer
                ORDER BY f.nzf_TerminPlatnosci,f.nzf_Id
                """, db);
            cmd.Parameters.Add("@payer",SqlDbType.Int).Value=payer;
            Bind(cmd);
            using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                if (rows.Count >= 2000) throw new InvalidOperationException("Ponad 2000 pozycji. Zawęź zakres.");
                payerTown=($"{reader[9]} {reader[10]}").Trim();
                payerNip=Convert.ToString(reader[11])?.Trim() ?? "";
                DateTime? due = reader.IsDBNull(4) ? null : reader.GetDateTime(4).Date;
                rows.Add(new(Convert.ToInt32(reader[0]),reader.GetString(1),reader.GetString(2),
                    Convert.ToString(reader[3]) ?? "",due?.ToString("dd.MM.yyyy"),
                    Convert.ToDecimal(reader[5]),Convert.ToDecimal(reader[6]),due < today,
                    reader.IsDBNull(7) ? null : reader.GetDateTime(7).ToString("dd.MM.yyyy"),
                    due.HasValue ? Math.Max(0,(today-due.Value).Days) : 0,Convert.ToInt32(reader[8])==40,
                    Convert.ToString(reader[12])?.Trim() ?? "", Convert.ToString(reader[13])?.Trim() ?? ""));
            }
        }
        var recipient = await documents.ReadPayerEmailAsync(options,payer,token);
        var debt=rows.Where(x=>x.Payable).Sum(x=>x.Remaining);
        var total = rows.Where(x=>!x.Payable).Sum(x=>x.Remaining);
        var overdue = rows.Where(x=>x.Late && !x.Payable).Sum(x=>x.Remaining);
        var revision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { today,payer,mode,kind,start,finish,status,recipient,rows,payerTown,payerNip })));
        var documentSigners = rows.Where(x=>!x.Payable && x.Remaining>0)
            .Select(x=>x.IssuedBy).Where(x=>x.Length>0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var signerOptions = documentSigners.Concat(recentSigners).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if(action=="statementRows") return new { rows,total,debt,overdue,recipient,revision,signerOptions,documentSigners };
        if(rows.Count==0 || revision!=ReadTextField(root,"revision",64))
            throw new InvalidOperationException("Rozrachunki lub adres e-mail zmieniły się. Odśwież listę.");
        rows=rows.Where(x=>!x.Payable && x.Remaining>0).ToList();
        if(rows.Count==0) throw new InvalidOperationException("Brak otwartych należności do wydruku.");
        string target=ReadTextField(root,"target",10);
        if(target is not ("save" or "preview" or "email")) throw new ArgumentException("Nieznana operacja.");
        StatementIssuer issuer;
        await using (var companyDb = new SqlConnection(options.BuildConnectionString()))
        {
            await companyDb.OpenAsync(token);
            issuer=await ReadStatementIssuer(companyDb,token);
        }
        static string H(string? s)=>WebUtility.HtmlEncode(s) ?? "";
        static string Money(decimal v)=>v.ToString("N2",System.Globalization.CultureInfo.GetCultureInfo("pl-PL"));
        static string JoinFields(string separator,params string[] items) =>
            string.Join(separator,items.Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct().Select(H));
        static string NipLine(string value) => value.Length==0 ? "" : $"<br>NIP {H(value)}";
        static string DisplayPhone(string value,bool cell)
        {
            string digits = string.Concat(value.Where(char.IsAsciiDigit));
            if (digits.Length!=9 || value.Any(c=>!char.IsAsciiDigit(c) && !" ()-".Contains(c))) return value;
            return cell ? $"{digits[..3]} {digits[3..6]} {digits[6..]}" :
                $"{digits[..2]} {digits[2..5]} {digits[5..7]} {digits[7..]}";
        }
        bool samePhone = issuer.Mobile.Length>0 &&
            issuer.Phone.Where(char.IsAsciiDigit).SequenceEqual(issuer.Mobile.Where(char.IsAsciiDigit));
        string phones=JoinFields(" · ",
            issuer.Phone.Length>0 && !samePhone ? "Tel. "+DisplayPhone(issuer.Phone,false) : "",
            issuer.Mobile.Length>0 ? "Kom. "+DisplayPhone(issuer.Mobile,true) : "");
        string contact=(phones.Length>0?"<br>"+phones:"")+(issuer.Email.Length>0?"<br>"+H(issuer.Email):"");
        string payment=issuer.Account.Length==0
            ? "<section><strong>Rachunek do wpłat</strong><br>Prosimy użyć numeru rachunku podanego na fakturze.</section>"
            : $"<section><strong>Rachunek do wpłat</strong><div class='number'>{H(issuer.Account)}</div><div class='bank'><span>{H(issuer.Bank)}</span><span>{H(issuer.Name)}</span></div></section>";
        string[] signers = documentSigners;
        if (root.TryGetProperty("signer", out var choice))
        {
            string? requested = choice.GetString();
            if (requested == "") signers = Array.Empty<string>();
            else if (requested is not null)
            {
                var person = signerOptions.FirstOrDefault(x=>string.Equals(x,requested,StringComparison.Ordinal));
                if (person is null)
                    throw new InvalidOperationException("Wybrany wystawca nie jest już dostępny w Subiekcie. Odśwież listę i wybierz ponownie.");
                signers = new[] { person };
            }
        }
        string signatureTitle = signers.Length>1 ? "Dokumenty wystawili" : "Wystawił(a)";
        string signature = string.Join("<br>",signers.Select(H));
        string range=mode switch { "late"=>"Po terminie","today"=>"Termin dzisiaj","future"=>"Przed terminem",
            "none"=>"Bez terminu",_=>"Otwarte" };
        if(status=="partial")range+=" · Częściowo rozliczone";
        if(start.HasValue)range+=$" · Od {start:dd.MM.yyyy}";
        if(finish.HasValue)range+=$" · Do {finish:dd.MM.yyyy}";
        var html=new StringBuilder($$"""
            <!doctype html><html lang="pl"><meta charset="utf-8"><style>
            body{font:10pt/1.5 'Segoe UI',sans-serif;color:#142c40}
            body{print-color-adjust:exact;-webkit-print-color-adjust:exact}
            header,.bank,aside div{display:flex;justify-content:space-between;gap:4mm}
            header{border-bottom:1.4pt solid #09665f;padding-bottom:3mm}
            h1{font-size:19pt;margin:0 0 1mm}header div:last-child{text-align:right}
            header b{color:#09665f;font-size:12pt}
            main{display:grid;grid-template-columns:50% 50%;margin:5mm 0 7mm}
            main div{overflow-wrap:anywhere;padding-right:4mm}
            main div+div{border-left:1px solid #cfdce3;padding:0 0 0 5mm}
            strong{color:#09665f;text-transform:uppercase;font-size:8.5pt;letter-spacing:.4pt}
            main b{white-space:pre-line;font-size:10.6pt}
            section{background:#eff7f6;border-left:3pt solid #09665f;padding:3mm 5mm;margin:6mm 0}
            .number{font-weight:bold;font-size:16pt;font-variant-numeric:tabular-nums}
            .bank span:last-child{text-align:right}.bank span{overflow-wrap:anywhere}
            .signature{margin-top:7mm;width:85mm;text-align:center;break-inside:avoid;overflow-wrap:anywhere}
            .signature div{min-height:12mm;padding-top:1mm;border-bottom:1px solid #879baa}
            .signature small{font-size:8pt;color:#455e70}
            p{font-size:9pt;color:#455e70}footer,main,header{break-inside:avoid}
            aside div{justify-content:flex-end;font-size:10pt}aside span{min-width:36mm}
            aside div:first-child{font-weight:bold;font-size:12pt}
            table{border-collapse:collapse;width:100%;table-layout:fixed;font-size:9pt;font-variant-numeric:tabular-nums}
            th,td{box-sizing:border-box;padding:5px 4px;border-bottom:1px solid #ccd7df;text-align:right;overflow-wrap:anywhere}
            th{background:#e7f2f6;line-height:1.25;vertical-align:middle;padding-block:7px}
            thead th+th{border-left:1px solid #aebfc8}
            th:first-child,td:first-child{width:16%;text-align:left;padding-left:8px}
            th:nth-child(2),td:nth-child(2){width:25%;text-align:left;padding-left:12px}
            th:nth-child(3),td:nth-child(3){width:16%;text-align:center}
            th:nth-child(4),td:nth-child(4){width:15%;text-align:center}
            th:nth-child(5),td:nth-child(5),th:nth-child(6),td:nth-child(6){width:14%;padding-right:7px}
            td:nth-child(5),td:nth-child(6){white-space:pre-wrap}
            tbody,tr,aside{break-inside:avoid;page-break-inside:avoid}
            tr.has-ksef td{border-bottom:0;padding-bottom:1px}
            tr.has-ksef{break-after:avoid}
            tr.ksef td{width:auto;text-align:left;white-space:nowrap;overflow-wrap:normal;color:#455e70;font-size:8.5pt;padding:0 8px 5px}
            aside{text-align:right;font-size:12pt;margin-top:5mm}
            </style><body>
            <header><div><h1>Informacja o stanie rozrachunków</h1>Należności w PLN · {{H(range)}}</div>
            <div><b>{{today:dd.MM.yyyy}}</b><br>Stan na dzień</div></header>
            <main><div><strong>Wystawca</strong><br><b>{{H(issuer.Name)}}</b><br>
            {{JoinFields(", ",issuer.Street,issuer.Town)}}{{NipLine(issuer.Nip)}}{{contact}}</div>
            <div><strong>Płatnik</strong><br><b>{{H(rows[0].Payer)}}</b><br>
            {{JoinFields(", ",rows[0].Address,payerTown)}}{{NipLine(payerNip)}}</div></main>
            <table><thead><tr><th>Data<br>powstania</th><th>Dokument</th><th>Termin<br>płatności</th><th>Dni<br>spóźnienia</th><th>Kwota<br>pierwotna</th><th>Pozostało<br>do zapłaty</th></tr></thead>
            """);
        foreach(var x in rows)
        {
            string css=x.Ksef.Length>0?" class='has-ksef'":"";
            html.Append($"<tbody><tr{css}><td>{x.Created ?? "—"}</td><td><b>{H(x.Number)}</b></td><td>{x.Due ?? "—"}</td><td>{(x.Due is null ? "—" : x.DaysLate.ToString())}</td><td>{Money(x.Original)}</td><td>{Money(x.Remaining)}</td></tr>");
            if (x.Ksef.Length>0)
                html.Append($"<tr class='ksef'><td colspan='6'>KSeF: {H(x.Ksef)}</td></tr>");
            html.Append("</tbody>");
        }
        html.Append($"</table><footer><aside><div>Razem do zapłaty<span>{Money(total)} zł</span></div><div>W tym po terminie<span>{Money(overdue)} zł</span></div></aside>{payment}</footer><p>Zestawienie ma charakter informacyjny. Ostatnie wpłaty mogą jeszcze nie być widoczne.</p><div class='signature'><b>{signatureTitle}</b><div>{signature}</div><small>Podpis osoby upoważnionej</small></div></body></html>");
        string name=$"Rozrachunki-{payer}-{today:yyyy-MM-dd}.pdf";
        string temporary=await CardPdfService.RenderAsync(this,html.ToString(),token,false,12,false);
        try
        {
            if(target=="preview")
                return new { base64=Convert.ToBase64String(await File.ReadAllBytesAsync(temporary,token)),name };
            if(target=="save")
            {
                using var dialog=new SaveFileDialog { Filter="Dokument PDF (*.pdf)|*.pdf",FileName=name,DefaultExt="pdf",AddExtension=true };
                if(dialog.ShowDialog(this)!=DialogResult.OK) return new { cancelled=true };
                CardPdfService.MoveToDestination(temporary,dialog.FileName);
            }
            else
            {
                var job=PdfMail.ComposeInBackground(temporary,name,recipient,statement:true);
                _=job.ContinueWith(t=> {
                    CrashLog.Write("ReactKL.Statement.Mail",t.Exception!);
                    if(!IsDisposed && IsHandleCreated) BeginInvoke(new Action(()=>MessageBox.Show(this,
                        "Nie udało się przygotować wiadomości. Sprawdź domyślny program pocztowy.","Rozrachunki")));
                },TaskContinuationOptions.OnlyOnFaulted);
            }
            return new { cancelled=false };
        }
        finally
        {
            try { File.Delete(temporary); }
            catch(IOException) { }
            catch(UnauthorizedAccessException) { }
        }
    }
}
