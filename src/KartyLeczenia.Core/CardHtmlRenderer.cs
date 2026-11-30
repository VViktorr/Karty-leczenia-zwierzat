using System.Net;
using System.Text;
using System.Text.RegularExpressions;
namespace KartyLeczenia;
public static class CardHtmlRenderer
{
    private static string AbbreviateWithdrawal(string text)
    {
        // Preserve durations, conditions and line breaks. Only shorten familiar labels and units.
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        text = Regex.Replace(text, @"\btkanki jadalne(?=\s*:)", "tk.", options);
        text = Regex.Replace(text, @"\bmleko(?=\s*:)", "ml.", options);
        return Regex.Replace(text, @"(?<=\d)\s+(?:godzina|godziny|godzin|godz\.)(?!\p{L})",
            " h", options);
    }

    public static string Render(Card card, decimal? doctorStampHeightMm = null)
    {
        var selected = card.Rows.Where(r => string.Equals(r.GetValueOrDefault("Drukuj"), "True", StringComparison.OrdinalIgnoreCase)).ToList();
        if (selected.Count == 0) throw new InvalidOperationException("Zaznacz co najmniej jedną pozycję do wydruku.");
        if (selected.Any(r => r.GetValueOrDefault("Sekcja (II lub III)") is not ("II" or "III"))) throw new InvalidOperationException("Wybierz sekcję II lub III dla każdej pozycji.");
        static string E(string? value) => WebUtility.HtmlEncode(value ?? "").Replace("\r\n", "\n").Replace("\n", "<br>");
        string F(string key) => E(card.Fields.GetValueOrDefault(key));
        string Fill(string key) => string.IsNullOrWhiteSpace(card.Fields.GetValueOrDefault(key)) ? "................................" : F(key);
        bool shortRoutes = card.Fields.GetValueOrDefault("Skróty dróg podania") == bool.TrueString;
        bool shortWithdrawals = card.Fields.GetValueOrDefault("Skróty karencji") == bool.TrueString;
        bool withdrawalBySpecies = card.Fields.GetValueOrDefault("Karencja wg gatunku") == bool.TrueString;
        string selectedSpecies = card.Fields.GetValueOrDefault("Gatunek karty") ?? "";
        var stamp = card.DoctorStampPng;
        bool showStamp = stamp is not null && CardSchema.HasPngHeader(stamp);
        var html = new StringBuilder("""
            <!doctype html><html lang="pl"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1"><title>Karta leczenia zwierząt</title>
            <style>
            @page {
                size:A4 landscape;
                margin:7mm;
                @bottom-right {
                    content:counter(page) "/" counter(pages);
                    font:8pt Arial,sans-serif;
                }
            }
            * {box-sizing:border-box} html,body {margin:0;padding:0;background:#fff;color:#000}
            body {font:8.5pt Arial,sans-serif} .sheet {width:100%;margin:0 auto}
            h1 {font-size:10pt;line-height:1.2;text-align:center;margin:0 0 4mm;font-weight:700}
            .section {font-size:10pt;margin:1.4mm 0 .6mm} .top {display:grid;grid-template-columns:19% 25% 36% 20%;gap:0;align-items:start;margin:0 0 3mm}
            .block {padding:0 3mm;text-align:center}.value {min-height:9mm;display:block;white-space:normal;overflow-wrap:anywhere;border-bottom:1px dotted #333;padding-bottom:1mm}
            .clinic-stamp {display:block;margin:auto;max-width:100%;max-height:16mm;width:auto;height:auto}
            .caption {font-size:8pt;line-height:1.15;margin-top:1mm}.date {padding:4mm 2mm 0;line-height:1.6}.number {font-size:10pt;font-weight:bold}.execution {font-size:9pt;margin:2mm 0 2mm 6mm}
            table {width:100%;border-collapse:collapse;table-layout:fixed} th,td {border:.3mm solid #111;overflow-wrap:anywhere;padding:1mm;line-height:1.13;vertical-align:top}
            th {font-weight:normal;text-align:center;vertical-align:middle;font-size:8.3pt} thead {display:table-header-group} tr {break-inside:auto;page-break-inside:auto}
            tbody td {height:8mm;font-size:8pt} .group {height:12mm;font-size:8.6pt} .columns {height:29mm} .lp {text-align:center} .empty td {height:7.5mm}
            /* Move the entire closing section to the next page when it doesn't fit. */
            .print-footer {position:relative;break-inside:avoid;page-break-inside:avoid}
            .print-footer.has-doctor-stamp {min-height:var(--doctor-stamp-height)}
            .statement {width:37%;margin:1mm 0 0 auto;font-size:8pt;line-height:1.1}
            .signatures {display:grid;grid-template-columns:58% 42%;padding-top:4.5mm;text-align:center}
            /* Original stamp placement and overlay are intentional. */
            .doctor-stamp {position:absolute;left:29%;bottom:0;transform:translateX(-50%);z-index:1;width:auto;height:auto;max-width:none;max-height:none;pointer-events:none}
            .signature {padding:0 8mm;min-height:10mm}.signature small {display:block;font-size:8pt}.results {border-top:.3mm solid #222;margin-top:2mm;padding-top:1mm;font-size:9pt}.footnote {font-size:7.5pt;margin-top:1mm}
            .tools {font-size:12px;background:#eef2f6;border:1px solid #cbd5e1;padding:10px;margin-bottom:12px} .source {font-size:12px;overflow-wrap:anywhere}
            @media screen {body {background:#e2e8f0;padding:20px}.sheet {width:297mm;min-height:210mm;background:white;padding:7mm;box-shadow:0 2px 15px #0002}.tools{max-width:283mm;margin:0 auto 12px}}
            @media print {.tools {display:none!important}.sheet {width:100%;padding:0;box-shadow:none} table,tbody {break-inside:auto;page-break-inside:auto} thead {break-inside:avoid;page-break-inside:avoid} tr.empty {break-inside:avoid;page-break-inside:avoid}}
            </style></head><body>
            """);
        html.Append("<div class='sheet'>");
        html.Append("""
            <h1>KSIĄŻKA LECZENIA ZWIERZĄT GOSPODARSKICH ORAZ ZWIERZĄT,<br>
            Z KTÓRYCH POZYSKANE TKANKI LUB PRODUKTY SĄ PRZEZNACZONE DO SPOŻYCIA PRZEZ LUDZI / EWIDENCJA LECZENIA ZWIERZĄT</h1>
            <div class="section">I.</div>
            """);
        string clinic = card.ClinicStampPng is { } clinicStamp && CardSchema.HasPngHeader(clinicStamp)
            ? $"<img class='clinic-stamp' alt='Pieczątka lecznicy' src='data:image/png;base64,{Convert.ToBase64String(clinicStamp)}'>"
            : Fill("Lecznica i adres");
        html.Append($"<div class='top'><div class='block'><div class='value'>{clinic}</div><div class='caption'>(nazwa i adres zakładu<br>leczniczego dla zwierząt)</div></div>");
        html.Append($"<div class='block'><div class='value'>{Fill("Właściciel i adres")}</div><div class='caption'>(imię, nazwisko i adres albo nazwa,<br>siedziba i adres posiadacza zwierzęcia)</div></div>");
        html.Append($"<div class='date'>zgłoszenie &nbsp; data / godz. {Fill("Zgłoszenie — data i godzina")}</div><div class='block'><div class='number'>Nr karty</div><div class='value'>{Fill("Nr karty")}</div></div></div>");
        html.Append($"<div class='execution'>wykonanie czynności lekarsko-weterynaryjnych &nbsp; data / godz. {Fill("Wykonanie — data i godzina")}</div><div class='section'>II.</div>");
        const string columns = "<colgroup><col style='width:3.8%'><col style='width:21.8%'><col style='width:7.6%'><col style='width:9.2%'><col style='width:11.8%'><col style='width:12.4%'><col style='width:18.4%'><col style='width:6.3%'><col style='width:8.7%'></colgroup>";
        html.Append("<table>" + columns + """
            <thead><tr><th rowspan="2">Lp.</th><th rowspan="2">Numer siedziby stada*) i opis<br>leczonego zwierzęcia<br>(gatunek, płeć,<br>numer identyfikacyjny,<br>sposób oznakowania, wiek,<br>masa ciała)</th>
            <th rowspan="2">Liczba<br>leczonych<br>zwierząt</th><th rowspan="2">Rozpoznanie<br>albo<br>wstępne<br>rozpoznanie<br>choroby</th>
            <th colspan="4" class="group">Zastosowane u poszczególnych zwierząt produkty lecznicze<br>lub nabyte przez posiadacza zwierzęcia produkty lecznicze weterynaryjne<br>lub pasze lecznicze</th>
            <th rowspan="2">Zabiegi<br>lecznicze<br>lub profi-<br>laktyczne,<br>zalecenia<br>lekarskie<br>oraz uwagi</th></tr><tr class="columns">
            <th>nazwa produktu<br>leczniczego/<br>produktu<br>leczniczego<br>weterynaryjnego/<br>paszy leczniczej</th>
            <th>nr serii produktu<br>leczniczego<br>lub produktu<br>leczniczego<br>weterynaryjnego</th>
            <th>ilość i dawkowanie<br>zastosowanego produktu<br>leczniczego lub ilość,<br>dawkowanie i okres<br>stosowania nabytego<br>produktu leczniczego<br>weterynaryjnego/paszy<br>leczniczej</th><th>okres<br>karencji</th></tr></thead><tbody>
            """);
        static string AnimalDescription(Dictionary<string, string> row)
        {
            string description = (row.GetValueOrDefault("Opis zwierząt / numer siedziby stada") ?? "").Trim();
            string numbers = (row.GetValueOrDefault("Numery zwierząt") ?? "").Trim();
            return string.Join("\n", new[] { description, numbers }
                .Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
        }

        static string GeneralSpecies(string value)
        {
            string name = value.Split('(', 2)[0].Trim();
            if (Regex.IsMatch(name, @"^(bydł|krow|ciel|jałów|buhaj|bycz)", RegexOptions.IgnoreCase))
                return "Bydło";
            if (Regex.IsMatch(name, @"^(świn|locha|lochy|prosi|warchl|tucznik|knur)", RegexOptions.IgnoreCase))
                return "Świnie";
            if (Regex.IsMatch(name, @"^(drób|kur\b|kur[ay]|kurcz|indyk|kaczk|gęś|gęsi)", RegexOptions.IgnoreCase))
                return "Drób";
            if (Regex.IsMatch(name, @"^(owc|jagnię|tryki?\b)", RegexOptions.IgnoreCase))
                return "Owce";
            if (Regex.IsMatch(name, @"^(koz[ay]|koźl|kozł)", RegexOptions.IgnoreCase))
                return "Kozy";
            return name;
        }

        static string FormatAnimalNumbers(string value)
        {
            string[] numbers = Regex.Split(value, @"[,;\r\n]+")
                .Select(number => number.Trim()).Where(number => number.Length > 0).ToArray();
            if (numbers.Length == 0 || numbers.Any(number =>
                !Regex.IsMatch(number, @"^(?:[A-Za-z]{1,3}\s*)?\d[\d/-]*$")))
                return value;
            string separator = numbers.Length <= 4 ? "\n" : ", ";
            return string.Join(separator, numbers.Select(number => number.ToUpperInvariant()));
        }

        void Rows(string section, int minimum)
        {
            var rows = selected.Where(r => r.GetValueOrDefault("Sekcja (II lub III)") == section).ToArray();
            string[] descriptions = rows.Select(AnimalDescription).ToArray();
            string[] counts = rows.Select(row => row.GetValueOrDefault("Liczba zwierząt", "")).ToArray();

            string AnimalCell(int index, string[] values, string groupField, ref int nextCell)
            {
                if (index < nextCell) return "";
                bool isDescription = groupField == CardSchema.AnimalDescriptionGroup;
                string? group = rows[index].GetValueOrDefault(groupField);
                string value = values[index];
                nextCell = index + 1;
                while (!string.IsNullOrEmpty(group) && nextCell < rows.Length &&
                    rows[nextCell].GetValueOrDefault(groupField) == group && values[nextCell] == value)
                    nextCell++;

                if (isDescription)
                {
                    // Older cards may have the default species in every animal-description cell.
                    string speciesName = (rows[index].GetValueOrDefault("Gatunek") ?? "").Trim();
                    if (string.IsNullOrEmpty(group) && speciesName.Length > 0 &&
                        (value.Length == 0 || string.Equals(value, speciesName, StringComparison.OrdinalIgnoreCase)))
                    {
                        while (nextCell < rows.Length &&
                            string.IsNullOrEmpty(rows[nextCell].GetValueOrDefault(groupField)) &&
                            string.Equals(rows[nextCell].GetValueOrDefault("Gatunek")?.Trim(), speciesName,
                                StringComparison.OrdinalIgnoreCase) &&
                            (descriptions[nextCell].Length == 0 ||
                                string.Equals(descriptions[nextCell], speciesName, StringComparison.OrdinalIgnoreCase)))
                            nextCell++;
                    }
                    string[] sourceSpecies = rows.Skip(index).Take(nextCell - index)
                        .Select(row => (row.GetValueOrDefault("Gatunek") ?? "").Trim())
                        .Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    string[] species = (selectedSpecies.Length > 0 ? new[] { selectedSpecies } : sourceSpecies).Select(GeneralSpecies)
                        .Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    string description = string.Join("\n", value.Split('\n')
                        .Select(line => line.Trim())
                        .Where(line => line.Length > 0 &&
                            !sourceSpecies.Contains(line, StringComparer.OrdinalIgnoreCase) &&
                            !species.Contains(line, StringComparer.OrdinalIgnoreCase)));
                    value = string.Join("\n", species.Append(FormatAnimalNumbers(description))
                        .Where(line => line.Length > 0));
                }
                int span = nextCell - index;
                return span > 1 ? $"<td rowspan='{span}'>{E(value)}</td>" : $"<td>{E(value)}</td>";
            }

            int nextDescription = 0, nextCount = 0, nextDiagnosis = 0;
            int index = 0;
            foreach (var row in rows)
            {
                string V(string key) => E(row.GetValueOrDefault(key));
                string description = AnimalCell(index, descriptions, CardSchema.AnimalDescriptionGroup, ref nextDescription);
                string count = AnimalCell(index, counts, CardSchema.AnimalCountGroup, ref nextCount);
                string diagnosisCell = "";
                if (index >= nextDiagnosis)
                {
                    string diagnosis = (row.GetValueOrDefault("Rozpoznanie") ?? "").Trim();
                    int groupEnd = Math.Min(nextDescription, nextCount);
                    nextDiagnosis = index + 1;
                    while (nextDiagnosis < groupEnd && string.Equals(
                        rows[nextDiagnosis].GetValueOrDefault("Rozpoznanie")?.Trim() ?? "",
                        diagnosis, StringComparison.Ordinal))
                        nextDiagnosis++;
                    int span = nextDiagnosis - index;
                    diagnosisCell = span > 1 ? $"<td rowspan='{span}'>{E(diagnosis)}</td>" : $"<td>{E(diagnosis)}</td>";
                }
                string notes = string.Join("\n", (row.GetValueOrDefault("Zalecenia / uwagi") ?? "").Split('\n')
                    .Where(line => !System.Text.RegularExpressions.Regex.IsMatch(line,
                        @"^\s*WZ\s+.+?, poz\. ID \d+, ruch ID \d*: .*; seria: .*; ważność: .+",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
                    .Replace("Sprawdź / uzupełnij serię i ważność.", "", StringComparison.OrdinalIgnoreCase).Trim();
                string routeText = row.GetValueOrDefault("Droga podania") ?? "";
                string route = string.IsNullOrWhiteSpace(routeText) ? "" :
                    "<br>" + E(shortRoutes ? AdministrationRouteLegend.Abbreviate(routeText) : routeText);
                string withdrawal = row.GetValueOrDefault("Karencja") ?? "";
                string verifiedShort = row.GetValueOrDefault("Krótka karencja z katalogu") ?? "";
                if ((shortWithdrawals || withdrawalBySpecies) && verifiedShort.Length > 0 &&
                    withdrawal == row.GetValueOrDefault("Pełna karencja odpowiadająca skrótowi") &&
                    row.GetValueOrDefault("Gatunek") == row.GetValueOrDefault("Gatunek odpowiadający skrótowi") &&
                    routeText == row.GetValueOrDefault("Droga odpowiadająca skrótowi"))
                    withdrawal = verifiedShort;
                if (withdrawalBySpecies)
                {
                    string species = GeneralSpecies(row.GetValueOrDefault("Gatunek") ?? "");
                    withdrawal = string.Join("\n", withdrawal.ReplaceLineEndings("\n").Split('\n')
                        .Where(line => !Regex.IsMatch(line.Trim(),
                            @"^Mleko:\s*Nie dotyczy(?:\s*\(nie są gatunkami produkującymi mleko przeznaczone do spożycia przez ludzi\))?\.?$",
                            RegexOptions.IgnoreCase))
                        .Select(line => Regex.Replace(line, @"^Tkanki(?: jadalne)?:\s*",
                            species.Length == 0 ? "Tkanki: " : "Tkanki: " + species + " — ",
                            RegexOptions.IgnoreCase)));
                }
                string replacement = string.IsNullOrWhiteSpace(row.GetValueOrDefault("Zamiennik produktu"))
                    ? "" : "<br><small>Zamiennik produktu: " + V("Zamiennik produktu") + "</small>";
                html.Append($"<tr><td class='lp'>{++index}</td>{description}{count}{diagnosisCell}<td>{V("Produkt")}{replacement}</td><td>{V("Seria")}</td><td>{V("Ilość wydana")}<br>{V("Dawkowanie i okres stosowania")}{route}</td><td>{E(shortWithdrawals ? AbbreviateWithdrawal(withdrawal) : withdrawal)}<br>{V("Produkt spożywczy")}</td><td>{E(notes)}</td></tr>");
            }
            for (; index < minimum; index++) html.Append("<tr class='empty'>" + string.Concat(Enumerable.Repeat("<td>&nbsp;</td>", 9)) + "</tr>");
        }
        Rows("II", 5); html.Append("</tbody></table><div class='section'>III. Potwierdzenie nabycia produktu leczniczego weterynaryjnego/paszy leczniczej</div><table>" + columns + "<tbody>");
        Rows("III", 3); html.Append("</tbody></table>");
        html.Append(AdministrationRouteLegend.Html);
        // Keep all closing text together while letting the stamp overlap it,
        // as it did before PR #5. The invisible minimum height only ensures
        // that the absolutely positioned PNG stays inside this print fragment.
        decimal stampHeight = doctorStampHeightMm is >= 1 and <= 150
            ? doctorStampHeightMm.Value : 30m;
        if (showStamp && !(doctorStampHeightMm is >= 1 and <= 150) && stamp!.Length >= 24)
        {
            int pixels = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(
                stamp.AsSpan(20, 4));
            if (pixels is > 0 and < 100000)
                stampHeight = pixels * 25.4m / 96m;
        }
        string footerStyle = showStamp
            ? " class='print-footer has-doctor-stamp' style='--doctor-stamp-height:" +
              stampHeight.ToString(System.Globalization.CultureInfo.InvariantCulture) + "mm'"
            : " class='print-footer'";
        html.Append("<div" + footerStyle + ">");
        html.Append("<div class='statement'>Oświadczam, że nabyte produkty lecznicze weterynaryjne/pasze lecznicze zostaną zastosowane zgodnie z zaleceniami lekarza weterynarii</div>");
        string doctor = showStamp ? "" : F("Lekarz i nr prawa wykonywania zawodu");
        html.Append($"<div class='signatures'><div class='signature'>{doctor}<br>........................................................<small>(podpis i pieczęć lekarza weterynarii)</small></div><div class='signature'><br>........................................................<small>(podpis posiadacza zwierzęcia)</small></div></div>");
        html.Append($"<div class='results'>IV. Wyniki badań uzupełniających: {Fill("Wyniki badań")}</div><div class='footnote'>*) W przypadku zwierząt znajdujących się w rejestrze zwierząt gospodarskich oznakowanych.</div>");
        if (showStamp)
        {
            string heightStyle = " style='height:" + stampHeight.ToString(System.Globalization.CultureInfo.InvariantCulture) + "mm;max-width:58%;object-fit:contain'";
            html.Append($"<img class='doctor-stamp'{heightStyle} alt='Pieczątka lekarza' src='data:image/png;base64,{Convert.ToBase64String(stamp!)}'>");
        }
        html.Append("</div></div>");
        html.Append("<details class='tools'><summary>Dokument źródłowy i źródła karencji (nie drukowane)</summary><p>" + F("Dokument źródłowy") + "</p>");
        foreach (var row in selected) html.Append("<p class='source'>" + E(row.GetValueOrDefault("Produkt")) + "<br>" + E(row.GetValueOrDefault("Źródło karencji")) + "<br>" + E(row.GetValueOrDefault("Status karencji")) + "</p>");
        html.Append("</details></body></html>");
        return html.ToString();
    }
}
