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
        string? Due, decimal Original, decimal Remaining, bool Late, string? Created, int DaysLate, bool Payable);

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
        var rows = new List<Receivable>();
        await using (var db = new SqlConnection(options.BuildConnectionString()))
        {
            await db.OpenAsync(token);
            using var cmd = new SqlCommand("""
                SELECT TOP (2001) f.nzf_Id,
                    COALESCE(NULLIF(LTRIM(RTRIM(f.nzf_NumerPelny)),N''),NULLIF(f.nzf_Tytulem,N''),N'Bez numeru'),
                    COALESCE(NULLIF(a.adr_NazwaPelna,''),a.adr_Nazwa,''),a.adr_Adres,
                    f.nzf_TerminPlatnosci,f.nzf_WartoscPierwotna,f.nzf_Wartosc,f.nzf_Data,f.nzf_Typ

                FROM dbo.nz__Finanse f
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
                DateTime? due = reader.IsDBNull(4) ? null : reader.GetDateTime(4).Date;
                rows.Add(new(Convert.ToInt32(reader[0]),reader.GetString(1),reader.GetString(2),
                    Convert.ToString(reader[3]) ?? "",due?.ToString("dd.MM.yyyy"),
                    Convert.ToDecimal(reader[5]),Convert.ToDecimal(reader[6]),due < today,
                    reader.IsDBNull(7) ? null : reader.GetDateTime(7).ToString("dd.MM.yyyy"),
                    due.HasValue ? Math.Max(0,(today-due.Value).Days) : 0,Convert.ToInt32(reader[8])==40));
            }
        }
        var recipient = await documents.ReadPayerEmailAsync(options,payer,token);
        var debt=rows.Where(x=>x.Payable).Sum(x=>x.Remaining);
        var total = rows.Where(x=>!x.Payable).Sum(x=>x.Remaining);
        var overdue = rows.Where(x=>x.Late && !x.Payable).Sum(x=>x.Remaining);
        var revision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { today,payer,mode,kind,start,finish,status,recipient,rows })));
        if(action=="statementRows") return new { rows,total,debt,overdue,recipient,revision };
        if(rows.Count==0 || revision!=ReadTextField(root,"revision",64))
            throw new InvalidOperationException("Rozrachunki lub adres e-mail zmieniły się. Odśwież listę.");
        rows=rows.Where(x=>!x.Payable && x.Remaining>0).ToList();
        if(rows.Count==0) throw new InvalidOperationException("Brak otwartych należności do wydruku.");
        string target=ReadTextField(root,"target",10);
        if(target is not ("save" or "preview" or "email")) throw new ArgumentException("Nieznana operacja.");
        var clinic=(await Task.Run(()=>clinicService.Load(),token)).Settings;
        static string H(string? s)=>WebUtility.HtmlEncode(s) ?? "";
        static string Money(decimal v)=>v.ToString("N2",System.Globalization.CultureInfo.GetCultureInfo("pl-PL"));
        string logo=clinic.UseClinicStamp && clinic.ClinicStampPng is {Length:>0} png
            ? $"<img style='float:right;max-width:48mm;max-height:23mm' src='data:image/png;base64,{Convert.ToBase64String(png)}'>" : "";
        string range=mode switch { "late"=>"Po terminie","today"=>"Termin dzisiaj","future"=>"Przed terminem",
            "none"=>"Bez terminu",_=>"Otwarte" };
        if(status=="partial")range+=" · Częściowo rozliczone";
        if(start.HasValue)range+=$" · Od {start:dd.MM.yyyy}";
        if(finish.HasValue)range+=$" · Do {finish:dd.MM.yyyy}";
        var html=new StringBuilder($$"""
            <!doctype html><html lang="pl"><meta charset="utf-8"><style>
            body{font:10pt/1.5 'Segoe UI',sans-serif;color:#142c40}
            h1{clear:both;padding-top:6mm;font-size:17pt}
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
            tr,aside{break-inside:avoid}aside{text-align:right;font-size:12pt;margin-top:5mm}
            </style><body>{{logo}}<b>{{H(clinic.Name)}}</b><br>{{H(clinic.Address)}}<br>{{H(clinic.Phone)}}
            <h1>Informacja o stanie rozrachunków</h1>
            <b>{{H(rows[0].Payer)}}</b><br>{{H(rows[0].Address)}}
            <p>Stan na {{today:dd.MM.yyyy}} · Należności w PLN · {{range}}</p>
            <table><thead><tr><th>Data<br>powstania</th><th>Dokument</th><th>Termin<br>płatności</th><th>Dni<br>spóźnienia</th><th>Kwota<br>pierwotna</th><th>Pozostało<br>do zapłaty</th></tr></thead><tbody>
            """);
        foreach(var x in rows)
            html.Append($"<tr><td>{x.Created ?? "—"}</td><td>{H(x.Number)}</td><td>{x.Due ?? "—"}</td><td>{(x.Due is null ? "—" : x.DaysLate.ToString())}</td><td>{Money(x.Original)}</td><td>{Money(x.Remaining)}</td></tr>");
        html.Append($"</tbody></table><aside><b>Razem {Money(total)} zł</b><br>W tym po terminie {Money(overdue)} zł</aside><p>Zestawienie ma charakter informacyjny. Ostatnie wpłaty mogą jeszcze nie być widoczne.</p></body></html>");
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
