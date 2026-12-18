using KartyLeczenia;
using Microsoft.Data.SqlClient;

namespace KartyLeczenia.ReactKL;

internal static class SubiektPermissions
{
    internal static async Task<object> CheckAsync(ConnectionOptions options, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(options.Server) || string.IsNullOrWhiteSpace(options.Database))
            throw new ArgumentException("Wpisz serwer i wybierz bazę podmiotu Subiekta.");
        await using var db = new SqlConnection(options.BuildConnectionString());
        await db.OpenAsync(token);
        using var cmd = new SqlCommand("""
            SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')), DB_NAME(), SUSER_SNAME(), USER_NAME(),
                   IS_SRVROLEMEMBER('sysadmin'), IS_MEMBER('db_owner'),
                   HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CONTROL'),
                   HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','VIEW DEFINITION'),
                   IS_MEMBER('db_datareader'), IS_MEMBER('db_datawriter');
            SELECT n.fullName,
                   HAS_PERMS_BY_NAME(n.fullName,'OBJECT','SELECT'),
                   HAS_PERMS_BY_NAME(n.fullName,'OBJECT','INSERT'),
                   HAS_PERMS_BY_NAME(n.fullName,'OBJECT','UPDATE'),
                   HAS_PERMS_BY_NAME(n.fullName,'OBJECT','DELETE'),
                   HAS_PERMS_BY_NAME(n.fullName,'OBJECT','ALTER')
            FROM sys.objects o
            CROSS APPLY (VALUES(QUOTENAME(SCHEMA_NAME(o.schema_id))+N'.'+QUOTENAME(o.name))) n(fullName)
            WHERE o.type IN ('U','V') AND o.is_ms_shipped=0
            ORDER BY n.fullName;
            """, db) { CommandTimeout=30 };
        using var reader=await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token))
            throw new InvalidOperationException("SQL Server nie zwrócił informacji o koncie.");
        string Text(int i)=>Convert.ToString(reader[i]) ?? "";
        bool? Flag(int i)=>reader.IsDBNull(i) ? null : Convert.ToInt32(reader[i])==1;
        string server=Text(0),database=Text(1),login=Text(2),user=Text(3);
        bool? admin=Flag(4),owner=Flag(5),control=Flag(6),metadata=Flag(7),
            dataReader=Flag(8),dataWriter=Flag(9);
        if (!await reader.NextResultAsync(token))
            throw new InvalidOperationException("Nie udało się sprawdzić tabel i widoków.");
        int count=0,readable=0,unknown=0,writable=0;
        var examples=new List<string>();
        string[] actions={"SELECT","INSERT","UPDATE","DELETE","ALTER"};
        while(await reader.ReadAsync(token))
        {
            count++;
            var rights=new List<string>();
            bool incomplete=false;
            for(int i=0;i<actions.Length;i++)
            {
                bool? allowed=Flag(i+1);
                if(allowed is null) incomplete=true;
                else if(allowed==true)
                {
                    if(i==0) readable++;
                    else rights.Add(actions[i]);
                }
            }
            if(incomplete)unknown++;
            if(rights.Count==0)continue;
            writable++;
            if(examples.Count<5)examples.Add(Text(0)+" — "+string.Join(", ",rights));
        }
        return new {server,database,login,user,admin,owner,control,metadata,dataReader,dataWriter,
                    count,readable,unknown,writable,examples};
    }
}
