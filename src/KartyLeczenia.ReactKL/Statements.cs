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
        string? Due, decimal Original, decimal Remaining, bool Late, string? Created, int DaysLate);

    private const string OpenReceivables = """
        FROM dbo.nz__Finanse f
        LEFT JOIN dbo.adr__Ewid a ON a.adr_IdObiektu=f.nzf_IdObiektu AND a.adr_TypAdresu=1
        WHERE f.nzf_Typ=39 AND f.nzf_TypObiektu=1 AND f.nzf_Wartosc>0

        """;

    private async Task<object> StatementAsync(ConnectionOptions options, string action,
        JsonElement root, CancellationToken token)
    {
        if (action == "statementPayers")
        {
            await using var db = new SqlConnection(options.BuildConnectionString());
            await db.OpenAsync(token);
            using var cmd = new SqlCommand("""
                SELECT k.kh_Id, n.ShortName, k.kh_Symbol
                FROM dbo.kh__Kontrahent k
                LEFT JOIN dbo.adr__Ewid a ON a.adr_IdObiektu=k.kh_Id AND a.adr_TypAdresu=1
                CROSS APPLY (VALUES (COALESCE(NULLIF(LTRIM(RTRIM(a.adr_Nazwa)),N''),
                    NULLIF(LTRIM(RTRIM(a.adr_NazwaPelna)),N''),k.kh_Symbol,N''))) n(ShortName)
                WHERE (@q=N'' OR CHARINDEX(@q,n.ShortName)>0 OR CHARINDEX(@q,k.kh_Symbol)>0
                       OR CHARINDEX(@q,a.adr_Adres)>0 OR CHARINDEX(@q,a.adr_Miejscowosc)>0
                       OR EXISTS (SELECT 1 FROM dbo.nz__Finanse doc
                           WHERE doc.nzf_TypObiektu=1 AND doc.nzf_IdObiektu=k.kh_Id AND doc.nzf_Typ=39
                             AND doc.nzf_Wartosc>0 AND CHARINDEX(@q,doc.nzf_NumerPelny)>0))
                  AND (@onlyOpen=0 OR EXISTS (SELECT 1
                """ + OpenReceivables + """
                    AND f.nzf_IdObiektu=k.kh_Id))
                ORDER BY n.ShortName,k.kh_Id
                OPTION (RECOMPILE)
                """, db);
            cmd.Parameters.Add("@onlyOpen",SqlDbType.Bit).Value=Flag(root,"onlyOpen");
            cmd.Parameters.Add("@q", SqlDbType.NVarChar, 100).Value = ReadTextField(root,"query",100).Trim();
            using var reader = await cmd.ExecuteReaderAsync(token);
            var results = new List<object>();
            while (await reader.ReadAsync(token))
                results.Add(new { id = Convert.ToInt32(reader[0]), name = Convert.ToString(reader[1]), symbol = Convert.ToString(reader[2])?.Trim() });
            return new { items = results };
        }

        int payer = Int(root,"payerId") ?? 0;
        string mode = ReadTextField(root,"mode",12);
        if (payer <= 0 || mode is not ("all" or "late" or "current"))
            throw new ArgumentException("Wybierz płatnika i zakres.");
        var today = DateTime.Today;
        var rows = new List<Receivable>();
        await using (var db = new SqlConnection(options.BuildConnectionString()))
        {
            await db.OpenAsync(token);
            using var cmd = new SqlCommand("""
                SELECT TOP (2001) f.nzf_Id,
                    COALESCE(NULLIF(LTRIM(RTRIM(f.nzf_NumerPelny)),N''),NULLIF(f.nzf_Tytulem,N''),N'Bez numeru'),
                    COALESCE(NULLIF(a.adr_NazwaPelna,''),a.adr_Nazwa,''),a.adr_Adres,
                    f.nzf_TerminPlatnosci,f.nzf_WartoscPierwotna,f.nzf_Wartosc,f.nzf_Data

                """ + OpenReceivables + """
                AND f.nzf_IdObiektu=@payer
                AND (@mode='all' OR (@mode='late' AND f.nzf_TerminPlatnosci<@today)
                     OR (@mode='current' AND f.nzf_TerminPlatnosci>=@today))
                ORDER BY f.nzf_TerminPlatnosci,f.nzf_Id
                """, db);
            cmd.Parameters.Add("@payer",SqlDbType.Int).Value=payer;
            cmd.Parameters.Add("@mode",SqlDbType.VarChar,12).Value=mode;
            cmd.Parameters.Add("@today",SqlDbType.Date).Value=today;
            using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                if (rows.Count >= 2000) throw new InvalidOperationException("Ponad 2000 pozycji. Zawęź zakres.");
                DateTime? due = reader.IsDBNull(4) ? null : reader.GetDateTime(4).Date;
                rows.Add(new(Convert.ToInt32(reader[0]),reader.GetString(1),reader.GetString(2),
                    Convert.ToString(reader[3]) ?? "",due?.ToString("dd.MM.yyyy"),
                    Convert.ToDecimal(reader[5]),Convert.ToDecimal(reader[6]),due < today,
                    reader.IsDBNull(7) ? null : reader.GetDateTime(7).ToString("dd.MM.yyyy"),
                    due.HasValue ? Math.Max(0,(today-due.Value).Days) : 0));
            }
        }
        var recipient = await documents.ReadPayerEmailAsync(options,payer,token);
        var total = rows.Sum(x=>x.Remaining);
        var overdue = rows.Where(x=>x.Late).Sum(x=>x.Remaining);
        var revision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { today,payer,mode,recipient,rows })));
        if(action=="statementRows") return new { rows,total,overdue,recipient,revision };
        if(rows.Count==0 || revision!=ReadTextField(root,"revision",64))
            throw new InvalidOperationException("Rozrachunki lub adres e-mail zmieniły się. Odśwież listę.");
        string target=ReadTextField(root,"target",10);
        if(target is not ("save" or "preview" or "email")) throw new ArgumentException("Nieznana operacja.");
        var clinic=(await Task.Run(()=>clinicService.Load(),token)).Settings;
        static string H(string? s)=>WebUtility.HtmlEncode(s) ?? "";
        static string Money(decimal v)=>v.ToString("N2",System.Globalization.CultureInfo.GetCultureInfo("pl-PL"));
        string logo=clinic.UseClinicStamp && clinic.ClinicStampPng is {Length:>0} png
            ? $"<img style='float:right;max-width:48mm;max-height:23mm' src='data:image/png;base64,{Convert.ToBase64String(png)}'>" : "";
        string range=mode=="all"?"Wszystkie otwarte":mode=="late"?"Po terminie":"Termin dziś lub później";
        var html=new StringBuilder($$"""
            <!doctype html><html lang="pl"><meta charset="utf-8"><style>
            body{font:10pt/1.5 'Segoe UI',sans-serif;color:#142c40}
            h1{clear:both;padding-top:6mm;font-size:17pt}table{border-collapse:collapse;width:100%}
            th,td{padding:6px;border-bottom:1px solid #ccd7df;text-align:right}
            th{background:#e7f2f6}td:first-child,th:first-child{text-align:left}
            tr,aside{break-inside:avoid}aside{text-align:right;font-size:12pt;margin-top:5mm}
            </style><body>{{logo}}<b>{{H(clinic.Name)}}</b><br>{{H(clinic.Address)}}<br>{{H(clinic.Phone)}}
            <h1>Informacja o stanie rozrachunków</h1>
            <b>{{H(rows[0].Payer)}}</b><br>{{H(rows[0].Address)}}
            <p>Stan na {{today:dd.MM.yyyy}} · Należności w PLN · {{range}}</p>
            <table><thead><tr><th>Data powstania</th><th>Dokument</th><th>Termin płatności</th><th>Pierwotnie</th><th>Pozostało</th></tr></thead><tbody>
            """);
        foreach(var x in rows)
            html.Append($"<tr><td>{x.Created ?? "—"}</td><td>{H(x.Number)}</td><td>{x.Due ?? "—"}</td><td>{Money(x.Original)}</td><td>{Money(x.Remaining)}</td></tr>");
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
