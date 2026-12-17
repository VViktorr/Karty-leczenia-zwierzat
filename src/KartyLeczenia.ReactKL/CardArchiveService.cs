using System.Data;
using System.Text.Json;
using KartyLeczenia;
using Microsoft.Data.SqlClient;

namespace KartyLeczenia.ReactKL;

/// <summary>
/// Archive operations are in C#, not React. Number allocation and duplicate
/// detection follow the SQL transaction protocol used by existing cards.
/// </summary>
internal sealed class CardArchiveService(ConnectionSettingsStore connectionStore)
{
    private readonly SharedClinicService clinicService = new(connectionStore);
    private SqlConnection Open()
    {
        var saved = connectionStore.Load().Options ??
            throw new InvalidOperationException("Brak połączenia do bazy archiwum SQL. Uzupełnij ustawienia archiwum.");
        var connection = new SqlConnection(new SqlConnectionStringBuilder(
            saved.BuildConnectionString("KartyLeczenia")) { ApplicationIntent = ApplicationIntent.ReadWrite }.ConnectionString);
        connection.Open();
        return connection;
    }

    internal sealed record ActiveCard(string Id, string? Number);

    internal async Task<ActiveCard?> FindActiveCardAsync(DocumentData document, CancellationToken token)
    {
        var options = connectionStore.Load().Options;
        if (options is null) return null;
        await using var db = new SqlConnection(new SqlConnectionStringBuilder(
            options.BuildConnectionString("KartyLeczenia"))
        { ApplicationIntent = ApplicationIntent.ReadWrite }.ConnectionString);
        await db.OpenAsync(token).ConfigureAwait(false);
        using var command = new SqlCommand("""
            SELECT TOP (1) id, card_year, card_sequence FROM dbo.treatment_cards
            WHERE source_scope=@scope AND document=@document AND deleted_at_utc IS NULL
            ORDER BY archive_order DESC;
            """, db) { CommandTimeout = 10 };
        command.Parameters.Add("@scope", SqlDbType.NVarChar, -1).Value = document.Scope;
        command.Parameters.Add("@document", SqlDbType.NVarChar, -1).Value = document.Number;
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) return null;
        string? number = reader.IsDBNull(1) || reader.IsDBNull(2) ? null :
            $"K/{reader.GetInt64(2)}/{reader.GetInt32(1):D4}";
        return new(reader.GetGuid(0).ToString("N"), number);
    }

    internal sealed record SaveResult(bool Duplicate, string? DuplicateId, string? Number, string? Id, string? Html = null);

    // The performance date, not the optional reporting date, controls card numbering
    // and the treatment date stored in the archive.
    internal static (int Year, DateTime TreatmentDate) GetCardDate(DateTime performed)
        => (performed.Year, performed.Date);

    internal SaveResult Save(DocumentData source, DateTime? reported, DateTime performed,
        string findings, bool confirmDuplicate, bool shortRoutes = false, bool shortWithdrawals = false,
        bool withdrawalBySpecies = false, string selectedSpecies = "")
    {
        if (source.Rows.All(x => !x.Printed))
            throw new InvalidOperationException("Zaznacz przynajmniej jeden lek do wydruku.");
        var clinic = clinicService.Load().Settings;
        string clinicInfo = clinic.CardText;
        string doctor = clinic.Doctor;

        var fields = new Dictionary<string, string>
        {
            ["Nr karty"] = "",
            ["Lecznica i adres"] = clinicInfo,
            ["Lekarz i nr prawa wykonywania zawodu"] = doctor,
            ["Właściciel i adres"] = source.Payer,
            ["Zgłoszenie — data i godzina"] = reported?.ToString("dd.MM.yyyy HH:mm") ?? "",
            ["Wykonanie — data i godzina"] = performed.ToString("dd.MM.yyyy HH:mm"),
            ["Wyniki badań"] = findings,
            ["Skróty dróg podania"] = shortRoutes.ToString(),
            ["Skróty karencji"] = shortWithdrawals.ToString(),
            ["Karencja wg gatunku"] = withdrawalBySpecies.ToString(),
            ["Gatunek karty"] = selectedSpecies,
            ["Dokument źródłowy"] = source.Number,
            ["Zakres mapowania towarów"] = source.Scope
        };
        var rows = CaptureRows(source);
        ValidateAnimalDetails(rows);
        var card = new Card(fields, rows)
        {
            ClinicStampPng = clinic.UseClinicStamp ? clinic.ClinicStampPng : null,
            DoctorStampPng = clinic.UseDoctorStamp ? clinic.DoctorStampPng : null
        };
        // Use existing core renderer validation before storing anything.
        _ = CardHtmlRenderer.Render(card);
        using var db = Open();
        using var tx = db.BeginTransaction(IsolationLevel.Serializable);
        using (var guard = Cmd(db, tx, """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource=N'KartyLeczenia.CardNumber',
              @LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=10000;
            IF @result<0 THROW 50016, N'Inne stanowisko zapisuje kartę. Spróbuj ponownie.', 1;
            """))
            guard.ExecuteNonQuery();
        string id = Guid.NewGuid().ToString("N");
        string client = string.Join(", ", source.Payer.Split('\n',
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        if (!confirmDuplicate && !string.IsNullOrWhiteSpace(source.Number))
        {
            using var duplicate = Cmd(db, tx, """
                SELECT TOP (1) id FROM dbo.treatment_cards WITH (UPDLOCK,HOLDLOCK)
                WHERE source_scope=@scope AND document=@document AND deleted_at_utc IS NULL
                ORDER BY archive_order DESC;
                """);
            duplicate.Parameters.Add("@scope", SqlDbType.NVarChar, -1).Value = source.Scope;
            duplicate.Parameters.Add("@document", SqlDbType.NVarChar, -1).Value = source.Number;
            if (duplicate.ExecuteScalar() is Guid other)
            {
                tx.Commit();
                return new(true, other.ToString("N"), null, null);
            }
        }
        var (year, treatmentDate) = GetCardDate(performed);
        long sequence;
        using (var next = Cmd(db, tx, """
            SELECT COALESCE(MAX(card_sequence), CONVERT(bigint,0)) + 1
            FROM dbo.treatment_cards WITH (UPDLOCK,HOLDLOCK)
            WHERE card_year=@year AND card_sequence IS NOT NULL;
            """))
        {
            next.Parameters.Add("@year", SqlDbType.Int).Value = year;
            sequence = Convert.ToInt64(next.ExecuteScalar());
        }
        string number = $"K/{sequence}/{year:D4}";
        fields["Nr karty"] = number;
        string html = CardPrintSettings.Render(card);
        string json = JsonSerializer.Serialize(card);
        using (var save = Cmd(db, tx, """
            INSERT INTO dbo.treatment_cards
              (id,source_scope,payer_id,client,document,treatment_date,search_text,
               card_json,print_json,card_year,card_sequence)
            VALUES
              (@id,@scope,@payer,@client,@document,@date,@search,@card,@print,@year,@sequence);
            """))
        {
            save.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = Guid.ParseExact(id,"N");
            save.Parameters.Add("@scope", SqlDbType.NVarChar,-1).Value = source.Scope;
            save.Parameters.Add("@payer", SqlDbType.Int).Value = (object?)source.PayerId ?? DBNull.Value;
            save.Parameters.Add("@client", SqlDbType.NVarChar,-1).Value = client;
            save.Parameters.Add("@document", SqlDbType.NVarChar,-1).Value = source.Number;
            save.Parameters.Add("@date", SqlDbType.Date).Value = treatmentDate;
            save.Parameters.Add("@search", SqlDbType.NVarChar,-1).Value = (client+" "+source.Number).ToUpperInvariant();
            save.Parameters.Add("@card", SqlDbType.NVarChar,-1).Value = json;
            save.Parameters.Add("@print", SqlDbType.NVarChar,-1).Value = json;
            save.Parameters.Add("@year", SqlDbType.Int).Value = year;
            save.Parameters.Add("@sequence", SqlDbType.BigInt).Value = sequence;
            save.ExecuteNonQuery();
        }
        tx.Commit();
        return new(false, null, number, id, html);
    }

    internal static string SafeJsonFileName(string cardNumber)
    {
        // Invalid Windows filename characters include the slashes in K/N/YYYY.
        string safe = string.Concat(cardNumber.Select(c =>
            char.IsControl(c) || Path.GetInvalidFileNameChars().Contains(c) ? '_' : c))
            .Trim(' ', '.', '_');
        return string.IsNullOrWhiteSpace(safe) ? "Karta-leczenia" : safe;
    }

    internal string ReadSavedJson(string id, bool trash)
    {
        using var db = Open();
        using var command = new SqlCommand("""
            SELECT print_json FROM dbo.treatment_cards WHERE id=@id AND
            ((@trash=0 AND deleted_at_utc IS NULL) OR (@trash=1 AND deleted_at_utc IS NOT NULL));
            """, db);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = Guid.ParseExact(id,"N");
        command.Parameters.Add("@trash", SqlDbType.Bit).Value = trash;
        return command.ExecuteScalar() as string ??
            throw new InvalidOperationException("Nie znaleziono zapisanej karty.");
    }

    internal string RenderSaved(string id, bool trash)
    {
        var card = JsonSerializer.Deserialize<Card>(ReadSavedJson(id,trash)) ??
            throw new InvalidDataException("Nie można odczytać zapisanej karty.");
        return CardPrintSettings.Render(card);
    }

    internal string RenderDraft(DocumentData source, DateTime? reported, DateTime performed, string findings,
        bool shortRoutes = false, bool shortWithdrawals = false,
        bool withdrawalBySpecies = false, string selectedSpecies = "")
    {
        var clinic = clinicService.Load().Settings;
        var fields = new Dictionary<string, string>
        {
            ["Nr karty"] = "(wersja robocza)",
            ["Lecznica i adres"] = clinic.CardText,
            ["Lekarz i nr prawa wykonywania zawodu"] = clinic.Doctor,
            ["Właściciel i adres"] = source.Payer,
            ["Zgłoszenie — data i godzina"] = reported?.ToString("dd.MM.yyyy HH:mm") ?? "",
            ["Wykonanie — data i godzina"] = performed.ToString("dd.MM.yyyy HH:mm"),
            ["Wyniki badań"] = findings,
            ["Skróty dróg podania"] = shortRoutes.ToString(),
            ["Skróty karencji"] = shortWithdrawals.ToString(),
            ["Karencja wg gatunku"] = withdrawalBySpecies.ToString(),
            ["Gatunek karty"] = selectedSpecies,
            ["Dokument źródłowy"] = source.Number,
            ["Zakres mapowania towarów"] = source.Scope
        };
        return CardPrintSettings.Render(new Card(fields,
            CaptureRows(source))
        {
            ClinicStampPng = clinic.UseClinicStamp ? clinic.ClinicStampPng : null,
            DoctorStampPng = clinic.UseDoctorStamp ? clinic.DoctorStampPng : null
        });
    }

    internal static void ValidateAnimalDetails(IReadOnlyList<Dictionary<string, string>> rows)
    {
        for (int index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (!string.Equals(row.GetValueOrDefault("Drukuj"), "True", StringComparison.OrdinalIgnoreCase))
                continue;
            string description = (row.GetValueOrDefault("Opis zwierząt / numer siedziby stada") ?? "").Trim();
            string species = (row.GetValueOrDefault("Gatunek") ?? "").Trim();
            bool hasDescription = description.Length > 0 &&
                (!string.IsNullOrWhiteSpace(row.GetValueOrDefault(CardSchema.AnimalDescriptionGroup)) ||
                 !string.Equals(description, species, StringComparison.OrdinalIgnoreCase));
            if (!hasDescription && string.IsNullOrWhiteSpace(row.GetValueOrDefault("Numery zwierząt")))
                throw new ArgumentException($"Pozycja {index + 1}: uzupełnij numery lub opis zwierząt.");
            string value = (row.GetValueOrDefault("Liczba zwierząt") ?? "").Trim();
            if (!int.TryParse(value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int count) || count <= 0)
                throw new ArgumentException($"Pozycja {index + 1}: podaj dodatnią całkowitą liczbę zwierząt.");
        }
    }

    private static List<Dictionary<string, string>> CaptureRows(DocumentData source)
        => source.Rows.Select(row =>
        {
            var values = new Dictionary<string, string>(row.Values);
            const string description = "Opis zwierząt / numer siedziby stada";
            if (row.Get("Domyślny gatunek") == "True" && row.Get(description) == "Bydło")
                values[description] = "";
            return values;
        }).ToList();

    private static SqlCommand Cmd(SqlConnection db, SqlTransaction tx, string query)
        => new(query, db, tx) { CommandTimeout = 20 };
}
