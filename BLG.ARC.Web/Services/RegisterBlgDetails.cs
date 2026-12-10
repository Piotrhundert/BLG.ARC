using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace BLG.ARC.Web.Services;

// Read-only view of the current BLG workbook. No automatic matching by product name or PO.
public sealed record RegisterExcelRow(long RowNumber, string? Date, string Tracking, string Vret,
    string Vendor, string PO, string Product, string? Quantity, string Status,
    IReadOnlyDictionary<string,string> Fields, bool Review, bool TrackingNotSeen)
{
    public string Get(string field) => Fields.GetValueOrDefault(field, "");
}
public sealed record RegisterExcelDetails(long? ImportId, string FileName, string ImportedUtc,
    string Message, IReadOnlyList<RegisterExcelRow> Rows);

internal static class RegisterBlgDetails
{
    private static string Id(string? value) => (value ?? "").Trim().ToUpperInvariant();
    private static bool ValidVret(string v) => v.StartsWith("VRET", StringComparison.Ordinal) && v.Length > 4;
    private static bool ValidMarket(string m) => m is "DE" or "FR" or "BE" or "SE" or "NL" or "PL" or "UK" or "ES" or "IT";
    public static RegisterExcelDetails Read(ArcDatabaseService database, VendorProfile p, long registerId)
    {
        var state=database.Read();if(!state.IsReady)throw new InvalidOperationException($"Baza niedostępna: {state.Error}");
        var builder=new SqliteConnectionStringBuilder(database.GetConnectionString()){Mode=SqliteOpenMode.ReadOnly};
        using var c=new SqliteConnection(builder.ToString());c.Open();using var tx=c.BeginTransaction(deferred:true);
        long import;string file,utc;
        using(var cmd=c.CreateCommand())
        {
            cmd.Transaction=tx;cmd.CommandText="SELECT Id,FileName,ImportedUtc FROM BlgReturnImports ORDER BY Id DESC LIMIT 1;";
            using var r=cmd.ExecuteReader();
            if(!r.Read())return new(null,"","","Nie zaimportowano jeszcze ewidencji Zwroty BLG (Excel).",[]);
            import=r.GetInt64(0);file=r.GetString(1);utc=r.GetString(2);
        }
        var vret=Id(p.Vret);var vendor=Id(p.VendorCode);var market=Id(p.Market);
        var allVrets=p.Summaries.Concat(p.Items).SelectMany(s=>s.Rows).Select(r=>Id(r.Get("ShipmentRequestId"))).Where(ValidVret).Distinct(StringComparer.Ordinal).ToArray();
        if(!ValidVret(vret)||vendor.Length==0||!ValidMarket(market)||allVrets.Length!=1||allVrets[0]!=vret)
            return new(import,file,utc,"Brak jednoznacznego VRET, konta lub rynku. Sprawdź powiązania w Weryfikacji Vendor.",[]);
        using(var cmd=c.CreateCommand())
        {
            cmd.Transaction=tx;cmd.CommandText="SELECT count(*) FROM ReturnRegister WHERE Id<>$id AND Vret=$vret AND VendorCode=$vendor AND Market=$market;";
            cmd.Parameters.AddWithValue("$id",registerId);cmd.Parameters.AddWithValue("$vret",vret);cmd.Parameters.AddWithValue("$vendor",vendor);cmd.Parameters.AddWithValue("$market",market);
            if(Convert.ToInt64(cmd.ExecuteScalar())>0)return new(import,file,utc,"Ten sam VRET występuje w innym profilu. Sprawdź Weryfikację Vendor; nie przypisano wierszy Excela.",[]);
        }
        var track=p.Tracking.Select(t=>Id(t.TrackingId)).Concat(p.Items.SelectMany(s=>s.Rows).Select(r=>Id(r.Get("TrackingNumber")))).Where(x=>x.Length>0).ToHashSet(StringComparer.Ordinal);
        var rows=new List<RegisterExcelRow>();
        using(var cmd=c.CreateCommand())
        {
            cmd.Transaction=tx;cmd.CommandText="""
                SELECT RowNumber,ReturnDate,Tracking,Vret,VendorRaw,PurchaseOrder,Product,Quantity,WorkStatus,RawJson,NeedsReview
                FROM OperationalBlgVendor WHERE ImportId=$import AND Vret=$vret AND VendorCode=$vendor AND Market=$market
                ORDER BY RowNumber;
                """;
            cmd.Parameters.AddWithValue("$import",import);cmd.Parameters.AddWithValue("$vret",vret);cmd.Parameters.AddWithValue("$vendor",vendor);cmd.Parameters.AddWithValue("$market",market);
            using var r=cmd.ExecuteReader();while(r.Read())
            {
                using var doc=JsonDocument.Parse(r.GetString(9));var fields=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                foreach(var field in doc.RootElement.EnumerateArray())
                    if(field.TryGetProperty("Header",out var h)&&h.GetString() is string name&&field.TryGetProperty("Value",out var v))fields[name]=v.ValueKind==JsonValueKind.String?v.GetString()??"":v.ToString();
                var tracking=r.GetString(2);var normalized=Id(tracking);
                rows.Add(new(r.GetInt64(0),r.IsDBNull(1)?null:r.GetString(1),tracking,r.GetString(3),r.GetString(4),r.GetString(5),r.GetString(6),r.IsDBNull(7)?null:r.GetString(7),r.GetString(8),fields,r.GetInt32(10)!=0,track.Count>0&&normalized.Length>0&&!track.Contains(normalized)));
            }
        }
        tx.Commit();return new(import,file,utc,rows.Count==0?"Brak wierszy z dokładnie tym VRET, kontem i rynkiem w aktywnym Excelu. Sprawdź również Weryfikację Vendor.":"Wiersze z aktualnego Excela o tym samym VRET, koncie i rynku (również zatwierdzone powiązania). Karta pól źródłowych pozostaje niezmieniona; wpis Excel nie stanowi automatycznego potwierdzenia przyjęcia.",rows);
    }
}
