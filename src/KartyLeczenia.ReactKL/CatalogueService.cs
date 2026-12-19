using System.Data;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using KartyLeczenia;

namespace KartyLeczenia.ReactKL;

internal sealed record CatalogueReference(string Symbol, string Name);
internal sealed record CatalogueListing(string Symbol, string Name, string Status, int Variants);
internal sealed record CatalogueVariantModel(
    int? Id = null, string Species = "", string Indication = "", string Route = "",
    string Dose = "", string Tissues = "", string Milk = "", string Remarks = "",
    string Source = "", string Short = "", string Price = "", string Pdf = "", string Eggs = "",
    string ShortTissues = "", string ShortMilk = "", string ShortEggs = "", string ShortFoodRestriction = "");
internal sealed record CatalogueProductModel(
    string Symbol, string Name, string RplId, string Description,
    string Revision, List<CatalogueVariantModel> Variants, bool NonMedicine = false);

/// <summary>
/// SQL catalogue adapter for the React client. Based on the existing SQL schema,
/// with concurrency protection, no implicit deletion of variants and no change
/// to stored ChPL wording unless the operator explicitly saves the edit.
/// </summary>
internal sealed class CatalogueService(ConnectionSettingsStore archiveSettings)
{
    private SqlConnection Open()
    {
        var options = archiveSettings.Load().Options ??
            throw new InvalidOperationException("Najpierw ustaw połączenie z bazą KartyLeczenia w Ustawieniach.");
        var db = new SqlConnection(new SqlConnectionStringBuilder(
            options.BuildConnectionString("KartyLeczenia"))
        { ApplicationIntent = ApplicationIntent.ReadWrite }.ConnectionString);
        db.Open();
        return db;
    }

    private static SqlCommand Command(SqlConnection db, string sql, SqlTransaction? tx = null)
        => new(sql, db, tx) { CommandTimeout = 30 };

    private static void CheckImported(SqlConnection db)
    {
        using var command = Command(db, """
            IF OBJECT_ID(N'dbo.catalog_import', N'U') IS NULL
                THROW 50003, N'Brak katalogu w bazie SQL.', 1;
            EXEC(N'IF NOT EXISTS (SELECT 1 FROM dbo.catalog_import WHERE id=1)
                THROW 50003, N''Brak zaimportowanego katalogu SQL.'', 1;');
            """);
        command.ExecuteNonQuery();
    }

    private static bool HasEggsColumn(SqlConnection db, SqlTransaction? tx = null)
    {
        using var probe = Command(db, "SELECT CASE WHEN COL_LENGTH(N'dbo.catalog_variants', N'eggs') IS NULL THEN 0 ELSE 1 END;", tx);
        return (int)probe.ExecuteScalar()! == 1;
    }

    private async Task<SqlConnection> OpenAsync(CancellationToken token)
    {
        var options = archiveSettings.Load().Options ??
            throw new InvalidOperationException("Najpierw ustaw połączenie z bazą KartyLeczenia w Ustawieniach.");
        var db = new SqlConnection(new SqlConnectionStringBuilder(
            options.BuildConnectionString("KartyLeczenia"))
        { ApplicationIntent = ApplicationIntent.ReadWrite }.ConnectionString);
        try
        {
            await db.OpenAsync(token).ConfigureAwait(false);
            return db;
        }
        catch
        {
            await db.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task CheckImportedAsync(SqlConnection db, CancellationToken token)
    {
        using var command = Command(db, """
            IF OBJECT_ID(N'dbo.catalog_import', N'U') IS NULL
                THROW 50003, N'Brak katalogu w bazie SQL.', 1;
            EXEC(N'IF NOT EXISTS (SELECT 1 FROM dbo.catalog_import WHERE id=1)
                THROW 50003, N''Brak zaimportowanego katalogu SQL.'', 1;');
            """);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    internal List<CatalogueListing> Search(string query) =>
        Task.Run(() => SearchAsync(query, CancellationToken.None)).GetAwaiter().GetResult();

    internal async Task<List<CatalogueListing>> SearchAsync(string query, CancellationToken token)
    {
        await using var db = await OpenAsync(token).ConfigureAwait(false);
        await CheckImportedAsync(db, token).ConfigureAwait(false);
        using var command = Command(db, """
            WITH Matches AS (
                SELECT TOP (200) p.symbol, p.name, p.status
                FROM dbo.catalog_products p
                WHERE COALESCE(p.decision, N'') <> N'NOT_MEDICINE'
                  AND (@query=N'' OR CHARINDEX(@query,p.name)>0 OR CHARINDEX(@query,p.symbol)>0)
                ORDER BY p.name,p.symbol
            )
            SELECT p.symbol, p.name, COALESCE(p.status,N''),
                (SELECT COUNT(v.id) FROM dbo.catalog_variants v WHERE v.symbol=p.symbol)
            FROM Matches p
            ORDER BY p.name,p.symbol;
            """);
        command.Parameters.Add("@query", SqlDbType.NVarChar, 120).Value = query.Trim();
        var result = new List<CatalogueListing>();
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            result.Add(new(reader.GetString(0), reader.GetString(1),
                reader.GetString(2), reader.GetInt32(3)));
        return result;
    }

    internal List<CatalogueReference> ReferenceProducts() =>
        Task.Run(() => ReferenceProductsAsync(CancellationToken.None)).GetAwaiter().GetResult();

    internal async Task<List<CatalogueReference>> ReferenceProductsAsync(CancellationToken token)
    {
        await using var db = await OpenAsync(token).ConfigureAwait(false);
        await CheckImportedAsync(db, token).ConfigureAwait(false);
        using var command = Command(db, """
            SELECT symbol, name FROM dbo.catalog_products
            WHERE COALESCE(decision, N'') <> N'NOT_MEDICINE'
            ORDER BY name, symbol;
            """);
        var result = new List<CatalogueReference>();
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            result.Add(new(reader.GetString(0), reader.GetString(1)));
        return result;
    }

    internal CatalogueProductModel Read(string symbol) => Read(symbol, null);

    internal CatalogueProductModel Read(MedicinePrice item) => Read(item.Symbol, item.Name);

    CatalogueProductModel Read(string symbol, string? subiektName)
    {
        if (string.IsNullOrWhiteSpace(symbol) || symbol.Length > 128)
            throw new ArgumentException("Wybierz kartotekę leku.");
        using var db = Open();
        CheckImported(db);
        using var tx = db.BeginTransaction(IsolationLevel.RepeatableRead);
        string name, rpl, description, revision, canonicalSymbol;
        using (var command = Command(db, """
            SELECT name,COALESCE(rpl_id,N''),COALESCE(description,N''),revision,
                   COALESCE(decision,N''),symbol
            FROM dbo.catalog_products WHERE UPPER(symbol)=UPPER(@symbol);
            """, tx))
        {
            command.Parameters.Add("@symbol", SqlDbType.NVarChar, 128).Value = symbol.Trim();
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                if (subiektName is not null)
                    return new(symbol, subiektName, "", "", "", []);
                throw new InvalidOperationException("Nie znaleziono kartoteki. Odśwież katalog.");
            }
            if (reader.GetString(4) == "NOT_MEDICINE")
                throw new InvalidOperationException("Produkt jest oznaczony jako nieleczniczy.");
            name = reader.GetString(0);
            rpl = reader.GetString(1);
            description = reader.GetString(2);
            revision = Convert.ToBase64String(reader.GetFieldValue<byte[]>(3));
            canonicalSymbol = reader.GetString(5);
            if (reader.Read()) throw new InvalidOperationException("Niejednoznaczny symbol kartoteki.");
        }

        var variants = new List<CatalogueVariantModel>();
        string eggs = HasEggsColumn(db, tx) ? "v.eggs" : "NULL";
        string shortColumns = CatalogueWithdrawalSql.Columns(CatalogueWithdrawalSql.Exists(db, tx), eggs);
        using (var command = Command(db, $"""
            SELECT v.id,v.species,v.indication,v.route,v.dose,v.edible_tissues,
                   v.milk,v.restrictions,v.source,v.withdrawal_short,
                   COALESCE(w.compact_text,N''),v.pdf_path,{eggs},{shortColumns}
            FROM dbo.catalog_variants v
            LEFT JOIN dbo.catalog_price_withdrawal w ON w.id=v.id
            WHERE v.symbol=@symbol ORDER BY v.id;
            """, tx))
        {
            command.Parameters.Add("@symbol", SqlDbType.NVarChar, 128).Value = canonicalSymbol;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                string Value(int i) => reader.IsDBNull(i) ? "" : reader.GetString(i);
                variants.Add(new(reader.GetInt32(0),Value(1),Value(2),Value(3),
                    Value(4),Value(5),Value(6),Value(7),Value(8),
                    Value(9),Value(10),Value(11),Value(12),Value(13),Value(14),Value(15),Value(16)));
            }
        }
        tx.Commit();
        return new(canonicalSymbol, subiektName ?? name, rpl, description, revision, variants);
    }

    /// <summary>
    /// Batch-load just the catalogue variants needed by one Subiekt document.
    /// Never queries by fuzzy product name, and does not change clinical data.
    /// Parameterized batches avoid opening one SQL connection per row.
    /// </summary>
    internal (Dictionary<string, List<CatalogueVariantModel>> Variants, HashSet<string> NonMedicines) VariantsForSymbols(
        IEnumerable<string> symbols) => Task.Run(() => VariantsForSymbolsAsync(symbols, CancellationToken.None))
            .GetAwaiter().GetResult();

    internal async Task<(Dictionary<string, List<CatalogueVariantModel>> Variants, HashSet<string> NonMedicines)> VariantsForSymbolsAsync(
        IEnumerable<string> symbols, CancellationToken token)
    {
        string[] unique = symbols.Select(x => x.Trim())
            .Where(x => x.Length is > 0 and <= 128)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(500).ToArray();
        var result = new Dictionary<string, List<CatalogueVariantModel>>(
            StringComparer.OrdinalIgnoreCase);
        var nonMedicines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (unique.Length == 0) return (result, nonMedicines);

        await using var db = await OpenAsync(token).ConfigureAwait(false);
        await CheckImportedAsync(db, token).ConfigureAwait(false);
        string eggs;
        bool hasShortColumns;
        using (var probe = Command(db, """
            SELECT CASE WHEN COL_LENGTH(N'dbo.catalog_variants', N'eggs') IS NULL THEN 0 ELSE 1 END,
                OBJECT_ID(N'dbo.catalog_variant_withdrawal', N'U');
            """))
        await using (var reader = await probe.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            await reader.ReadAsync(token).ConfigureAwait(false);
            eggs = reader.GetInt32(0) == 1 ? "v.eggs" : "NULL";
            hasShortColumns = !reader.IsDBNull(1);
        }
        string shortColumns = CatalogueWithdrawalSql.Columns(hasShortColumns, eggs);
        foreach (var batch in unique.Chunk(90))
        {
            var args = batch.Select((_, i) => "@symbol" + i).ToArray();
            string query = $"""
                SELECT p.symbol,v.id,v.species,v.indication,v.route,v.dose,
                       v.edible_tissues,v.milk,v.restrictions,v.source,
                       v.withdrawal_short,COALESCE(w.compact_text,N''),v.pdf_path,COALESCE(p.decision,N''),{eggs},{shortColumns}
                FROM dbo.catalog_products p
                LEFT JOIN dbo.catalog_variants v ON v.symbol=p.symbol
                LEFT JOIN dbo.catalog_price_withdrawal w ON w.id=v.id
                WHERE UPPER(p.symbol) IN (
                """ + string.Join(",", args) + """
                )
                ORDER BY p.symbol,v.id;
                """;
            using var cmd = Command(db, query);
            for (int i = 0; i < batch.Length; i++)
                cmd.Parameters.Add(args[i], SqlDbType.NVarChar, 128)
                    .Value = batch[i].ToUpperInvariant();
            await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                string Value(int index) => reader.IsDBNull(index)
                    ? "" : reader.GetString(index);
                string symbol = reader.GetString(0);
                if (Value(13) == "NOT_MEDICINE")
                {
                    nonMedicines.Add(symbol);
                    continue;
                }
                if (reader.IsDBNull(1)) continue;
                if (!result.TryGetValue(symbol, out var variants))
                {
                    variants = [];
                    result.Add(symbol, variants);
                }
                variants.Add(new(reader.GetInt32(1),Value(2),Value(3),
                    Value(4),Value(5),Value(6),Value(7),Value(8),
                    Value(9),Value(10),Value(11),Value(12),Value(14),Value(15),Value(16),Value(17),Value(18)));
            }
        }
        return (result, nonMedicines);
    }

    internal void Save(CatalogueProductModel product, IReadOnlyDictionary<string, byte[]> uploads,
        SqlConnection? replacementDb = null, int[]? replaceVariantIds = null)
    {
        if (product.Symbol.Length is < 1 or > 128 || product.Name.Length is < 1 or > 1000 ||
            product.RplId.Length > 200 || product.Description.Length > 15000 ||
            product.Variants.Count > 250)
            throw new ArgumentException("Zbyt długie dane kartoteki lub zbyt wiele wariantów.");

        // Null/empty revision means an entirely new catalogue product,
        // the same INSERT-versus-rowversion rule as the final WinForms.
        bool creating = string.IsNullOrWhiteSpace(product.Revision);
        if (product.NonMedicine && (!creating || product.Variants.Count != 0))
            throw new ArgumentException("Oznaczenie „To nie lek” jest dostępne przy dodawaniu nowej kartoteki bez wariantów.");
        byte[]? revision = null;
        if (!creating)
        {
            try { revision = Convert.FromBase64String(product.Revision); }
            catch (FormatException ex) { throw new ArgumentException(
                "Brak poprawnej wersji kartoteki. Odśwież dane.", ex); }
            if (revision.Length != 8)
                throw new ArgumentException("Niepoprawny znacznik wersji. Odśwież dane.");
        }
        else if (product.Variants.Any(variant => variant.Id is not null))
            throw new ArgumentException(
                "Nowa kartoteka nie może modyfikować wariantów istniejących leków.");

        var existingIds = new HashSet<int>();
        foreach (var v in product.Variants)
        {
            if (v.Id is int id && !existingIds.Add(id))
                throw new ArgumentException("Ten sam wariant występuje dwukrotnie.");
            if (v.Id is null && (string.IsNullOrWhiteSpace(v.Species) ||
                string.IsNullOrWhiteSpace(v.Route) || string.IsNullOrWhiteSpace(v.Dose)))
                throw new ArgumentException("Nowy wariant wymaga gatunku, drogi i dawkowania.");
            foreach (string value in new[] { v.Species,v.Indication,v.Route,v.Dose,v.Tissues,
                v.Milk,v.Eggs,v.Remarks,v.Source,v.Short,v.Price,v.Pdf })
                if (value.Length > 10000)
                    throw new ArgumentException("Pole wariantu jest zbyt długie.");
            if (new[] {v.ShortTissues,v.ShortMilk,v.ShortEggs,v.ShortFoodRestriction}.Any(value => value.Length > 1000))
                throw new ArgumentException("Skrócony zapis może mieć maksymalnie 1000 znaków.");
            if (v.Pdf.Length > 450) throw new ArgumentException("Za długa ścieżka PDF.");
        }

        if ((replacementDb is null) != (replaceVariantIds is null) ||
            (replaceVariantIds is not null && (creating || existingIds.Count != 0 ||
             replaceVariantIds.Length == 0 || product.Variants.Count == 0)))
            throw new InvalidOperationException("Nieprawidłowy tryb zastępowania wariantów.");
        using var owned = replacementDb is null ? Open() : null;
        var db = replacementDb ?? owned!;
        CheckImported(db);
        bool hasShortWithdrawal = CatalogueWithdrawalSql.Exists(db);
        if (!hasShortWithdrawal && product.Variants.Any(v =>
            new[] {v.ShortTissues,v.ShortMilk,v.ShortEggs,v.ShortFoodRestriction}.Any(value => !string.IsNullOrWhiteSpace(value))))
            throw new InvalidOperationException("Na serwerze uruchom scripts/Setup-SharedArchive.sql przed zapisem krótkich karencji.");
        bool hasEggs = HasEggsColumn(db);
        if (!hasEggs && product.Variants.Any(v => !string.IsNullOrWhiteSpace(v.Eggs)))
            throw new InvalidOperationException("Przed zapisaniem karencji dla jaj uruchom na serwerze scripts/Upgrade-CatalogueEggWithdrawal.sql.");
        string eggsField = hasEggs ? "v.eggs" : "NULL";
        string eggColumn = hasEggs ? ",eggs" : "";
        string eggValue = hasEggs ? ",@eggs" : "";
        string eggUpdate = hasEggs ? ",eggs=@eggs" : "";
        using var tx = db.BeginTransaction(IsolationLevel.Serializable);
        using (var command = Command(db, creating ? """
            IF EXISTS(SELECT 1 FROM dbo.catalog_products WITH(UPDLOCK,HOLDLOCK)
                WHERE UPPER(symbol)=UPPER(@symbol))
                THROW 50004,N'Kartoteka już istnieje. Wczytaj ją ponownie.',1;
            IF @nonMedicine = 1
                INSERT dbo.catalog_products(symbol,name,description,rpl_id,status,decision)
                    VALUES(@symbol,@name,@description,@rpl,N'To nie lek',N'NOT_MEDICINE');
            ELSE
                INSERT dbo.catalog_products(symbol,name,description,rpl_id,status)
                    VALUES(@symbol,@name,@description,@rpl,N'Wprowadzono w aplikacji');
            """ : """
            UPDATE dbo.catalog_products SET name=@name,description=@description,rpl_id=@rpl
            WHERE symbol=@symbol AND revision=@revision
              AND COALESCE(decision,N'')<>N'NOT_MEDICINE';
            IF @@ROWCOUNT=0 THROW 50004,N'Kartoteka zmieniła się na innym stanowisku. Odśwież ją przed zapisem.',1;
            """, tx))
        {
            command.Parameters.Add("@symbol",SqlDbType.NVarChar,128).Value=product.Symbol;
            if (creating)
                command.Parameters.Add("@nonMedicine",SqlDbType.Bit).Value=product.NonMedicine;
            else
                command.Parameters.Add("@revision",SqlDbType.Binary,8).Value=revision!;
            command.Parameters.Add("@name",SqlDbType.NVarChar,-1).Value=product.Name;
            command.Parameters.Add("@description",SqlDbType.NVarChar,-1).Value=product.Description;
            command.Parameters.Add("@rpl",SqlDbType.NVarChar,-1).Value=NullIfEmpty(product.RplId);
            command.ExecuteNonQuery();
        }

        // The revision check, removal and inserts share one serializable transaction.
        if (replaceVariantIds is not null)
        {
            var current = new HashSet<int>();
            using (var read = Command(db, """
                SELECT id FROM dbo.catalog_variants WITH (UPDLOCK, HOLDLOCK) WHERE symbol=@symbol;
                """, tx))
            {
                read.Parameters.Add("@symbol", SqlDbType.NVarChar, 128).Value = product.Symbol;
                using var reader = read.ExecuteReader();
                while (reader.Read()) current.Add(reader.GetInt32(0));
            }
            if (current.Count != replaceVariantIds.Length || !current.SetEquals(replaceVariantIds))
                throw new InvalidOperationException("Lista wariantów uległa zmianie. Odśwież kartotekę.");
            using var remove = Command(db, """
                DELETE FROM dbo.catalog_variants WHERE symbol=@symbol;
                IF @@ROWCOUNT <> @expected THROW 50005,N'Nie udało się zastąpić wszystkich wariantów.',1;
                """, tx);
            remove.Parameters.Add("@symbol", SqlDbType.NVarChar, 128).Value = product.Symbol;
            remove.Parameters.Add("@expected", SqlDbType.Int).Value = current.Count;
            remove.ExecuteNonQuery();
        }

        foreach (var variant in product.Variants)
        {
            if (uploads.TryGetValue(variant.Pdf, out var content))
            {
                using var add = Command(db, """
                    IF NOT EXISTS (SELECT 1 FROM dbo.catalog_documents WITH (UPDLOCK,HOLDLOCK) WHERE path=@path)
                        INSERT dbo.catalog_documents(path,pdf) VALUES (@path,@pdf);
                    """,tx);
                add.Parameters.Add("@path",SqlDbType.NVarChar,450).Value=variant.Pdf;
                add.Parameters.Add("@pdf",SqlDbType.VarBinary,-1).Value=content;
                add.ExecuteNonQuery();
            }

            string shortText=variant.Short,priceText=variant.Price;
            if (variant.Id is int currentId)
            {
                // Never retain a stale generated withdrawal abbreviation after
                // an operator changes tissues or milk but leaves the old short text.
                using var previous = Command(db, $"""
                    SELECT v.edible_tissues,v.milk,v.withdrawal_short,
                           COALESCE(w.compact_text,N''),{eggsField}
                    FROM dbo.catalog_variants v WITH (UPDLOCK)
                    LEFT JOIN dbo.catalog_price_withdrawal w ON w.id=v.id
                    WHERE v.symbol=@symbol AND v.id=@id;
                    """,tx);
                previous.Parameters.Add("@symbol",SqlDbType.NVarChar,128).Value=product.Symbol;
                previous.Parameters.Add("@id",SqlDbType.Int).Value=currentId;
                using var reader=previous.ExecuteReader();
                if (!reader.Read()) throw new InvalidOperationException(
                    "Wariant został zmieniony lub usunięty. Odśwież kartotekę.");
                string oldTissues=reader.IsDBNull(0)?"":reader.GetString(0);
                string oldMilk=reader.IsDBNull(1)?"":reader.GetString(1);
                string oldShort=reader.IsDBNull(2)?"":reader.GetString(2);
                string oldPrice=reader.GetString(3);
                string oldEggs=reader.IsDBNull(4)?"":reader.GetString(4);
                bool changed=oldTissues!=variant.Tissues || oldMilk!=variant.Milk || oldEggs!=variant.Eggs;
                if (changed && shortText==oldShort) shortText="";
                if (changed && priceText==oldPrice) priceText="";
            }
            using var write=Command(db,variant.Id is null ? $"""
                INSERT dbo.catalog_variants(symbol,name,rpl_id,species,indication,route,dose,
                    edible_tissues,milk,restrictions,source,card_text,pdf_path,withdrawal_short{eggColumn})
                OUTPUT INSERTED.id
                VALUES(@symbol,@name,@rpl,@species,@indication,@route,@dose,
                    @tissues,@milk,@remarks,@source,@card,@pdf,@short{eggValue});
                """ : $"""
                UPDATE dbo.catalog_variants SET species=@species,indication=@indication,
                    route=@route,dose=@dose,edible_tissues=@tissues,milk=@milk,
                    restrictions=@remarks,source=@source,card_text=@card,
                    pdf_path=@pdf,withdrawal_short=@short{eggUpdate}
                OUTPUT INSERTED.id WHERE id=@id AND symbol=@symbol;
                """,tx);
            write.Parameters.Add("@symbol",SqlDbType.NVarChar,128).Value=product.Symbol;
            if (variant.Id is int id) write.Parameters.Add("@id",SqlDbType.Int).Value=id;
            else
            {
                write.Parameters.Add("@name",SqlDbType.NVarChar,-1).Value=product.Name;
                write.Parameters.Add("@rpl",SqlDbType.NVarChar,-1).Value=NullIfEmpty(product.RplId);
            }
            void Add(string name,string value) =>
                write.Parameters.Add(name,SqlDbType.NVarChar,-1).Value=value;
            Add("@species",variant.Species);Add("@indication",variant.Indication);
            Add("@route",variant.Route);Add("@dose",variant.Dose);
            Add("@tissues",variant.Tissues);Add("@milk",variant.Milk);Add("@eggs",variant.Eggs);
            Add("@remarks",variant.Remarks);Add("@source",variant.Source);
            Add("@short",shortText);
            write.Parameters.Add("@pdf",SqlDbType.NVarChar,450).Value=NullIfEmpty(variant.Pdf);
            string full=string.Join(", ",new[]{
                string.IsNullOrWhiteSpace(variant.Tissues)?"":"tk. "+variant.Tissues,
                string.IsNullOrWhiteSpace(variant.Milk)?"":"ml. "+variant.Milk,
                string.IsNullOrWhiteSpace(variant.Eggs)?"":"jaja: "+variant.Eggs
            }.Where(x=>x.Length>0));
            Add("@card",string.Join(" · ",new[]{
                variant.Species,variant.Indication,variant.Route,variant.Dose,full,variant.Remarks
            }.Where(x=>!string.IsNullOrWhiteSpace(x))));
            if (write.ExecuteScalar() is not int savedId)
                throw new InvalidOperationException("Wariant został zmieniony lub usunięty.");
            using var price=Command(db,"""
                UPDATE dbo.catalog_price_withdrawal SET compact_text=@text WHERE id=@id;
                IF @@ROWCOUNT=0
                    INSERT dbo.catalog_price_withdrawal(id,compact_text) VALUES(@id,@text);
                """,tx);
            price.Parameters.Add("@id",SqlDbType.Int).Value=savedId;
            price.Parameters.Add("@text",SqlDbType.NVarChar,-1).Value=
                !string.IsNullOrWhiteSpace(priceText)?priceText:
                !string.IsNullOrWhiteSpace(shortText)?shortText:full;
            price.ExecuteNonQuery();
            if (hasShortWithdrawal)
                CatalogueWithdrawalSql.Save(db, tx, savedId, variant);
        }
        tx.Commit();
    }

    internal string[] SavedPdfPaths(string symbol)
    {
        using var db = Open();
        using var command = Command(db, """
            SELECT DISTINCT d.path
            FROM dbo.catalog_variants v
            INNER JOIN dbo.catalog_documents d ON d.path=v.pdf_path
            WHERE v.symbol=@symbol AND DATALENGTH(d.pdf)>0
            ORDER BY d.path;
            """);
        command.Parameters.Add("@symbol", SqlDbType.NVarChar, 128).Value = symbol;
        using var reader = command.ExecuteReader();
        var paths = new List<string>();
        while (reader.Read()) paths.Add(reader.GetString(0));
        return paths.ToArray();
    }

    internal byte[] ReadPdf(string path)
    {
        if (path.Length is < 1 or > 450) throw new ArgumentException("Nieprawidłowy dokument PDF.");
        using var db = Open();
        using var command = Command(db, """
            SELECT CASE WHEN DATALENGTH(pdf) <= 26214400 THEN pdf ELSE NULL END
            FROM dbo.catalog_documents WHERE path=@path;
            """);
        command.Parameters.Add("@path",SqlDbType.NVarChar,450).Value=path;
        byte[] bytes = command.ExecuteScalar() as byte[] ??
            throw new InvalidOperationException("Brak PDF lub dokument przekracza 25 MB.");
        if (!bytes.AsSpan().StartsWith("%PDF-"u8))
            throw new InvalidDataException("W bazie SQL znajduje się nieprawidłowy PDF.");
        return bytes;
    }

    private static object NullIfEmpty(string value) =>
        string.IsNullOrWhiteSpace(value)?DBNull.Value:value;
}
