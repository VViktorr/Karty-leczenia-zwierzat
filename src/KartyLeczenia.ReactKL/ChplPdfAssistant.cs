using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace KartyLeczenia.ReactKL;

/// <summary>
/// Conservative, OFFLINE ChPL extraction. This is an editable proposal, not
/// an authoritative interpretation of veterinary dosage or withdrawal times.
/// Never invent values or write directly to SQL.
/// </summary>
internal static class ChplPdfAssistant
{
    internal sealed record Proposal(
        IReadOnlyList<CatalogueVariantModel> Variants,
        string Evidence,
        IReadOnlyList<string> Warnings);

    private static readonly (string Name, string Pattern)[] Species =
    [
        ("Bydło", @"\b(bydł[aoeu]|bydła|bydło|krowy|krów|cielęta|cieląt)\b"),
        ("Świnie", @"\b(świnie|świń|świnia|prosięta|prosiąt|lochy|loch)\b"),
        ("Owce", @"\b(owce|owiec|owca|jagnięta|jagniąt)\b"),
        ("Kozy", @"\b(kozy|kóz|koza|koźlęta|koźląt)\b"),
        ("Konie", @"\b(konie|koni|koń|klacze|klaczy|źrebięta|źrebiąt)\b"),
        ("Psy", @"\b(psy|psów|pies|psa|szczenięta|szczeniąt)\b"),
        ("Koty", @"\b(koty|kotów|kot|kota|kocięta|kociąt)\b"),
        ("Kury", @"\b(kury|kur|kurczęta|kurcząt)\b"),
        ("Indyki", @"\b(indyki|indyków|indyk)\b")
    ];

    private static readonly (string Route, string Pattern)[] Routes =
    [
        ("dożylna", @"\b(dożyln\w*|intravenous)\b|\b(?:i\.v\b\.?|(?-i:IV)\b)"),
        ("domięśniowa", @"\b(domięśniow\w*|intramuscular)\b|\b(?:i\.m\b\.?|(?-i:IM)\b)"),
        ("podskórna", @"\b(podskórn\w*|subcutaneous)\b|\b(?:s\.c\b\.?|(?-i:SC)\b)"),
        ("doustna", @"\b(doustn\w*|oralnie|per os)\b"),
        ("dowymieniowa", @"\b(dowymieniow\w*|dosutkow\w*|intramammary)\b"),
        ("na skórę", @"\b(naskórn\w*|na skórę|spot.on|pour.on)\b")
    ];

    private static bool Has(string text, string pattern) =>
        Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string Clean(string value) => Regex.Replace(
        value.Replace('\u00a0', ' ').Trim(), @"[ \t]+", " ");

    /// <summary>Only the two recognized official Polish veterinary ChPL layouts.</summary>
    private static string ExtractSection(string text, params string[] sectionNumbers)
    {
        foreach (string number in sectionNumbers)
        {
            // Headings must begin on their own line; avoid matching section numbers
            // embedded in a dosage, date, registration number or bibliography.
            var match = Regex.Match(text, @"(?im)^\s*" + Regex.Escape(number) +
                @"\.?[ \t\r\n]+[^\r\n]{0,160}\r?\n");
            if (!match.Success) continue;

            int start = match.Index + match.Length;
            var next = Regex.Match(text[start..], @"(?m)^[ \t]*(?:[34]\.\d{1,2}\.?\s+\S|[1-9]\.\s*\p{Lu})");
            int length = next.Success ? next.Index : text.Length - start;
            return Clean(text.Substring(start, Math.Min(length, 20000)));
        }
        return "";
    }

    private static string ExtractLeafletSection(string text, int number, string heading)
    {
        var match = Regex.Match(text, @"(?im)^[ \t]*" + number +
            @"\.[ \t]*(?:" + heading + @")[^\r\n]*\r?\n");
        if (!match.Success) return "";
        int start = match.Index + match.Length;
        var next = Regex.Match(text[start..], @"(?m)^[ \t]*\d{1,2}\.[ \t]+\p{L}");
        int length = next.Success ? next.Index : text.Length - start;
        return Clean(text.Substring(start, Math.Min(length, 20000)));
    }

    private static string ForSpecies(string text, string species, int count)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        if (count == 1) return text;

        // Multi-species documents: associate data only when a species has an
        // explicit own heading/label. Do not apply whole-page doses to all.
        string label = species switch
        {
            "Bydło" => "Bydło|Cielęta|Krowy",
            "Świnie" => "Świnie|Prosięta|Lochy",
            "Owce" => "Owce|Jagnięta",
            "Kozy" => "Kozy|Koźlęta",
            "Konie" => "Konie|Klacze",
            "Psy" => "Psy",
            "Koty" => "Koty",
            "Kury" => "Kury|Kurczęta",
            "Indyki" => "Indyki",
            _ => Regex.Escape(species)
        };
        var match = Regex.Match(text, @"(?im)^\s*(?:" + label + @")\s*[:\-–]\s*");
        if (!match.Success) return "";
        var after = text[(match.Index + match.Length)..];
        var nextLabel = Regex.Match(after, @"(?im)^\s*(?:Bydło|Cielęta|Krowy|Świnie|Prosięta|Lochy|Owce|Jagnięta|Kozy|Koźlęta|Konie|Klacze|Psy|Koty|Kury|Kurczęta|Indyki)\s*[:\-–]\s*");
        return Clean(nextLabel.Success ? after[..nextLabel.Index] : after);
    }

    // Keep source wording. A conversion in parentheses is part of the same dose.
    private const RegexOptions DoseOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Amount = @"(?<![\d.,])\d+(?:[.,]\d+)?\s*(?:mg|[µμu]g|mcg|g|ml|j\.?\s*m\.?|IU|tablet\w*|kapsuł\w*|dawk\w*)(?!\w)";
    private const string Conversion = @"\(\s*(?:t\.?\s*j\.?|czyli|co odpowiada|odpowiednik)\s*[^()]{0,180}\)";
    private const string Intro = @"(?:pojedyncze\s+|jednorazowe\s+)?(?:(?:wstrzyknięcie|iniekcja|podanie|podawać|podać|droga podania|drogą)\s*(?::\s*)?)?";
    private const string LinkToDose = @"\s*(?:[:–—-]\s*)?(?:(?:w\s+dawce|dawka|podawać|podać)\s*(?::\s*)?)?";

    internal static Dictionary<string, string> SplitRouteDoses(string text, string[] routes)
    {
        var empty = new Dictionary<string, string>();
        if (routes.Length < 2 || text.Length > 20000 ||
            Has(text, @"\b(?:nie|nigdy|zakaz|wyłącznie|tylko|przeciwwskazan\w*|zamiast|następnie|odpowiednio|kolejno|zależnie|zależności|alternatywnie)\b"))
            return empty;

        var hits = Routes.SelectMany(r => Regex.Matches(text, r.Pattern, DoseOptions)
            .Cast<Match>().Select(m => (Route: r.Route, Start: m.Index, End: m.Index + m.Length)))
            .OrderBy(x => x.Start).ToArray();
        if (hits.Length != routes.Length || hits.Select(x => x.Route).Distinct().Count() != routes.Length)
            return empty;

        static bool OneDose(string value)
        {
            var conversions = Regex.Matches(value, Conversion, DoseOptions);
            if (conversions.Count > 1 || (conversions.Count == 1 &&
                Regex.Matches(conversions[0].Value, Amount, DoseOptions).Count != 1)) return false;
            var plain = Regex.Replace(value, Conversion, " ", DoseOptions);
            return Regex.Matches(plain, Amount, DoseOptions).Count == 1 &&
                !Has(plain, @"\d\s*(?:[-–—/]|lub|albo|do)\s*\d|\b(?:lub|albo|oraz)\s+\d");
        }

        // All route mentions must form one uninterrupted list of alternatives.
        bool alternatives = true;
        for (int i = 1; i < hits.Length; i++)
        {
            string gap = text[hits[i - 1].End..hits[i].Start].Trim();
            if (!(i < hits.Length - 1 && gap == ",") && !Has(gap, @"^(?:lub|albo|/)$"))
                alternatives = false;
        }
        string before = text[..hits[0].Start].TrimStart();
        string after = text[hits[^1].End..];
        if (alternatives && OneDose(text) &&
            ((Has(before, "^" + Intro + "$") && Has(after, "^" + LinkToDose + Amount)) ||
             (Has(before, @"^(?:dawka\s*:?\s*)?" + Amount) &&
              Has(before, @"(?:kg|masy ciała|m\.c\.|podawać|podać|wstrzyknąć|drogą)\s*$") &&
              Has(after, @"^\s*[.]?\s*$"))))
            return routes.ToDictionary(route => route, _ => text);

        // Separate instructions require explicit boundaries, a complete dose per
        // route and no unassigned introduction or extra sentence.
        if (!Has(before, @"^(?:[-•–]\s*)?" + Intro + "$")) return empty;
        var result = new Dictionary<string, string>();
        for (int i = 0; i < hits.Length; i++)
        {
            int start = i == 0 ? 0 : hits[i].Start;
            int end = i + 1 == hits.Length ? text.Length : hits[i + 1].Start;
            if (i + 1 < hits.Length)
            {
                var boundary = Regex.Match(text[hits[i].End..end], @"(?:[;.]\s+|;\s*|\r?\n\s*)(?:[-•–]\s*)?$");
                if (!boundary.Success) return empty;
                end = hits[i].End + boundary.Index;
            }
            string block = text[start..end].Trim();
            if (!Has(text[hits[i].End..end], "^" + LinkToDose + Amount) ||
                !OneDose(block) || Regex.IsMatch(block, @"[.]\s+\p{Lu}") ||
                Has(block, @";|\b(?:obie|obu|wszystkich|każdej)\b"))
                return empty;
            result.Add(hits[i].Route, block);
        }
        return result;
    }

    private static string ExtractWithdrawal(string text, bool milk)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        // Do not mistake other species' withdrawal times for this species.
        string label = milk ? "Mleko" : "(?:Tkanki jadalne|Tkanki|Mięso i podroby|Mięso)";
        var found = Regex.Match(text, @"(?im)^[ \t]*" + label + @"[ \t]*[:\-–][ \t]*([^\r\n]*)");
        if (!found.Success) return "";
        string inline = Clean(found.Groups[1].Value);
        if (inline.Length > 0) return inline;

        // A heading on its own line can introduce several mutually exclusive
        // conditions. Keep the whole contiguous bullet block or leave it empty.
        var bullets = Regex.Match(text[(found.Index + found.Length)..],
            @"^(?:\r?\n[ \t]*[●•▪][ \t]+[^\r\n]+)+");
        return bullets.Success ? Clean(bullets.Value) : "";
    }

    internal static IReadOnlyList<(string Title, Proposal Data)> ReadAll(string pdfFile)
    {
        var evidence = new StringBuilder();
        using var pdf = PdfDocument.Open(pdfFile);
        if (pdf.NumberOfPages > 300)
            throw new InvalidDataException("Dokument ma zbyt wiele stron do bezpiecznej analizy.");
        for (int i = 1; i <= pdf.NumberOfPages; i++)
        {
            evidence.AppendLine(ContentOrderTextExtractor.GetText(pdf.GetPage(i)));
            evidence.AppendLine();
        }

        var text = evidence.ToString();
        if (text.Length < 250)
            throw new InvalidDataException(
                "PDF nie zawiera odczytywalnej warstwy tekstowej. Potrzebna jest tekstowa ChPL lub OCR skanu.");

        return ParseProducts(text);
    }

    internal static IReadOnlyList<(string Title, Proposal Data)> ParseProducts(string text)
    {
        text = text.Replace('\u00a0', ' ').Replace('\f', '\n');
        var annex = Regex.Match(text, @"(?im)^[ \t]*ANEKS[ \t]+(?:II|III)\b");
        string main = annex.Success ? text[..annex.Index] : text;
        var heads = Regex.Matches(main,
            @"(?im)^[ \t]*1\.\s*NAZWA\s+(?:WETERYNARYJNEGO\s+)?PRODUKTU\s+LECZNICZEGO(?:\s+WETERYNARYJNEGO)?[ \t]*");
        if (heads.Count > 60) throw new InvalidDataException("Zbyt wiele produktów w pojedynczej ChPL.");
        var parts = new List<(string Title, Proposal Data)>();
        const string targetHeader = @"(?im)^[ \t]*(?:3\.1|4\.1)\.?\s+(?:Docelowe\s+gatunki|Gatunki\s+docelowe)";
        int total = Regex.Matches(main, targetHeader).Count;
        for (int i = 0; i < heads.Count; i++)
        {
            int start = heads[i].Index + heads[i].Length;
            int end = i + 1 < heads.Count ? heads[i + 1].Index : main.Length;
            string part = main[start..end].Trim();
            var next = Regex.Match(part, @"(?im)^[ \t]*2\.\s*SKŁAD\b");
            if (!next.Success || !Regex.IsMatch(part, targetHeader)) continue;
            string title = Regex.Replace(part[..next.Index].Trim(), @"\s+", " ");
            if (title.Length is 0 or > 500) continue;
            parts.Add((title, ParseSingle(part, false)));
        }
        if ((total > 1 && parts.Count != total) || (heads.Count > 1 && parts.Count != heads.Count))
            throw new InvalidDataException("Nie można bezpiecznie rozdzielić produktów w ChPL. Wybierz PDF jednej mocy lub uzupełnij dane ręcznie.");
        if (parts.Count == 0) parts.Add(("", ParseSingle(total > 0 ? main : text, true)));
        return parts;
    }

    private static Proposal ParseSingle(string text, bool allowLeaflet)
    {
        var warnings = new List<string>();
        var target = ExtractSection(text, "3.1", "4.1");
        var indications = ExtractSection(text, "3.2", "4.2");
        var dose = ExtractSection(text, "3.9", "4.9");
        var withdrawal = ExtractSection(text, "3.12", "4.11");

        bool leaflet = false;
        if (allowLeaflet && string.IsNullOrWhiteSpace(target))
        {
            var heading = Regex.Match(text, @"(?im)^[ \t]*(?:B\.[ \t]*)?ULOTKA INFORMACYJNA\b");
            if (heading.Success)
            {
                string leafletText = text[heading.Index..];
                target = ExtractLeafletSection(leafletText, 3, "Docelowe gatunki zwierząt");
                indications = ExtractLeafletSection(leafletText, 4, "Wskazania lecznicze");
                dose = ExtractLeafletSection(leafletText, 8, "Dawkowanie dla każdego gatunku");
                withdrawal = ExtractLeafletSection(leafletText, 10, "Okres(?:y)? karencji");
                leaflet = true;
                warnings.Add("Rozpoznano ulotkę informacyjną. Przed zapisem porównaj propozycje z aktualną ChPL.");
            }
        }

        if (string.IsNullOrWhiteSpace(target))
            warnings.Add("Nie rozpoznano sekcji gatunków docelowych. Nie utworzono wariantów.");
        if (string.IsNullOrWhiteSpace(dose))
            warnings.Add("Nie znaleziono sekcji dawkowania. Dawki pozostają puste.");
        if (string.IsNullOrWhiteSpace(indications))
            warnings.Add("Nie znaleziono sekcji wskazań.");
        if (string.IsNullOrWhiteSpace(withdrawal))
            warnings.Add("Nie znaleziono sekcji karencji.");

        var species = Species.Where(x => Has(target, x.Pattern)).Select(x => x.Name).Distinct().ToArray();
        if (species.Length == 0 && !string.IsNullOrWhiteSpace(target))
            warnings.Add("Gatunki docelowe mają nieznany zapis. Uzupełnij je ręcznie.");
        if (species.Length > 1)
            warnings.Add("Dokument obejmuje kilka gatunków. Uzupełniane są tylko sekcje jednoznacznie przypisane do gatunku.");

        var result = new List<CatalogueVariantModel>();
        foreach (var animal in species)
        {
            string doseForAnimal = ForSpecies(dose, animal, species.Length);
            string indicationForAnimal = ForSpecies(indications, animal, species.Length);
            string withdrawalForAnimal = ForSpecies(withdrawal, animal, species.Length);
            var routes = Routes.Where(r => Has(doseForAnimal, r.Pattern)).Select(r => r.Route).ToArray();

            var byRoute = SplitRouteDoses(doseForAnimal, routes);
            if (routes.Length == 0)
            {
                warnings.Add($"{animal}: nie rozpoznano drogi podania. Wymagana ręczna weryfikacja.");
                routes = [""];
            }
            else if (routes.Length > 1 && byRoute.Count == 0)
            {
                warnings.Add($"{animal}: nie można jednoznacznie przypisać dawek do dróg podania. Sprawdź fragment źródłowy i uzupełnij dawki ręcznie.");
            }
            else if (routes.Length > 1)
            {
                warnings.Add(byRoute.Values.Distinct().Count() == 1
                    ? $"{animal}: jedna dawka dla alternatywnych dróg podania. Wybierz właściwą drogę i sprawdź zapis w ChPL."
                    : $"{animal}: rozdzielono dawkowanie według dróg podania. Sprawdź każdą propozycję w ChPL.");
            }
            if (string.IsNullOrWhiteSpace(doseForAnimal))
                warnings.Add($"{animal}: brak jednoznacznego dawkowania dla tego gatunku.");
            string milk = ExtractWithdrawal(withdrawalForAnimal, true);
            if (milk.Length == 0 && Has(withdrawalForAnimal, @"(?m)^[ \t]*Mleko[ \t]*:"))
                warnings.Add($"{animal}: sprawdź pełny zapis karencji dla mleka w rozpoznanym fragmencie.");
            foreach (string route in routes)
                result.Add(new CatalogueVariantModel(
                    Species: animal,
                    Indication: indicationForAnimal,
                    Route: route,
                    Dose: routes.Length > 1 ? byRoute.GetValueOrDefault(route, "") : doseForAnimal,
                    Tissues: ExtractWithdrawal(withdrawalForAnimal, false),
                    Milk: milk,
                    Source: leaflet ? "Propozycja z ulotki – wymaga weryfikacji z ChPL"
                        : "Propozycja automatyczna z ChPL – wymaga weryfikacji"));
        }

        // Display full evidence to the operator, including extraction failures.
        var report = $"GATUNKI DOCELOWE\r\n{target}\r\n\r\nWSKAZANIA\r\n{indications}\r\n\r\nDAWKOWANIE\r\n{dose}\r\n\r\nKARENCJA\r\n{withdrawal}";
        return new Proposal(result, report, warnings);
    }
}
