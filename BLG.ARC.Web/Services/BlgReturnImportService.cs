using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using ExcelDataReader;
using Microsoft.Data.Sqlite;

namespace BLG.ARC.Web.Services;

public sealed record BlgImport(long Id,string FileName,string ImportedUtc,string SheetName,int Rows,int Review);
public sealed record BlgRow(long RowNumber,string? Date,string Tracking,string Vret,string VendorRaw,string VendorCode,string Market,string PO,string Product,string? Quantity,string Status,string RawJson,string WarningsJson,bool Review);
public sealed record BlgImportResult(BlgImport Import,bool Duplicate);
public sealed record BlgPage(BlgImport? Active,int Filtered,IReadOnlyList<BlgRow> Rows,IReadOnlyList<BlgImport> History);

// A BLG workbook is a separate observation of operational records, not a Vendor import.
public sealed class BlgReturnImportService(ArcDatabaseService database)
{
    private const int MaxBytes=50*1024*1024, MaxRows=250000;
    private readonly object gate=new();
    private static readonly CultureInfo Inv=CultureInfo.InvariantCulture;
    private static readonly string[] Headers=["Data","Nr zwrotu/lp","Nr Vret","Powód zwrotu","Vendor konto","PO","Produkt","Ilość szt","Status","Nr faktury","Uwagi","Invoice","Customer Case","Rodzaj - DISPUTE","Numer - DISPUTE","Status - DISPUTE","Cena jednostkowa","waluta","Wartość zwrotu $"];
    private const string ImportCols="Id,FileName,ImportedUtc,SheetName,RowCount,ReviewCount";
    private const string RowCols="RowNumber,ReturnDate,Tracking,Vret,VendorRaw,VendorCode,Market,PurchaseOrder,Product,Quantity,WorkStatus,RawJson,WarningsJson,NeedsReview";
    public string ImportDirectory=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"BLG.ARC","BlgReturnImport");
    private string EnsureDirectory()
    {
        if(string.IsNullOrWhiteSpace(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)))throw new InvalidOperationException("Brak lokalnego katalogu użytkownika.");
        var path=ImportDirectory;database.ValidateStorageDirectory(path);Directory.CreateDirectory(path);ArcDatabaseService.RejectLinks(path);return path;
    }
    private static bool IsWorkbook(string name)=>!string.IsNullOrWhiteSpace(name)&&name==Path.GetFileName(name)&&!name.StartsWith("~$",StringComparison.Ordinal)&&string.Equals(Path.GetExtension(name),".xlsx",StringComparison.OrdinalIgnoreCase);
    public IReadOnlyList<string> ListLocalFiles()=>Directory.EnumerateFiles(EnsureDirectory(),"*",new EnumerationOptions{RecurseSubdirectories=false,IgnoreInaccessible=false,AttributesToSkip=FileAttributes.ReparsePoint}).Select(Path.GetFileName).OfType<string>().Where(IsWorkbook).OrderBy(x=>x,StringComparer.OrdinalIgnoreCase).ToArray();
    private SqliteConnection Open()
    {
        var state=database.Read();if(!state.IsReady)throw new InvalidOperationException($"Baza niedostępna: {state.Error}");
        var c=new SqliteConnection(database.GetConnectionString());try{c.Open();return c;}catch{c.Dispose();throw;}
    }
    private static SqliteCommand Cmd(SqliteConnection c,SqliteTransaction tx,string sql,params (string Name,object? Value)[] ps)
    {var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;foreach(var p in ps)cmd.Parameters.AddWithValue(p.Name,p.Value??DBNull.Value);return cmd;}
    private static BlgImport ReadImport(SqliteDataReader r)=>new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetInt32(4),r.GetInt32(5));
    private static BlgRow ReadRow(SqliteDataReader r)=>new(r.GetInt64(0),r.IsDBNull(1)?null:r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),r.GetString(6),r.GetString(7),r.GetString(8),r.IsDBNull(9)?null:r.GetString(9),r.GetString(10),r.GetString(11),r.GetString(12),r.GetInt64(13)!=0);
    private static string Text(object? v)=>v switch{null=>"",string s=>s,DateTime dt=>dt.ToString("yyyy-MM-dd'T'HH:mm:ss",Inv),double d=>d.ToString("R",Inv),_=>Convert.ToString(v,Inv)??""};
    private static string IdText(object? v,string? fmt,List<string> warnings,string name)
    {
        if(v is double d)
        {
            warnings.Add($"{name}: komórka liczbowa Excela – sprawdź dokładność i zera wiodące.");
            if(d>=0&&d==Math.Truncate(d))
            {var s=d.ToString("0",Inv);if(fmt is not null&&fmt.Length is >0 and <=40&&fmt.All(ch=>ch=='0'))s=s.PadLeft(fmt.Length,'0');return s;}
        }
        return Text(v).Trim();
    }
    private static string? Date(object? value,List<string> warnings)
    {
        if(value is null||string.IsNullOrWhiteSpace(Text(value)))return null;
        if(value is DateTime dt)return dt.ToString("yyyy-MM-dd",Inv);
        if(value is double n&&n>=1&&n<=2958465)
        {try{return DateTime.FromOADate(n).ToString("yyyy-MM-dd",Inv);}catch(ArgumentException){}}
        if(DateTime.TryParseExact(Text(value).Trim(),new[]{"d.M.yyyy","d/M/yyyy","yyyy-MM-dd","yyyy-MM-dd'T'HH:mm:ss"},Inv,DateTimeStyles.None,out var date))return date.ToString("yyyy-MM-dd",Inv);
        warnings.Add("Nie rozpoznano daty.");return null;
    }
    private static string? Quantity(object? value,List<string> warnings)
    {
        if(value is null||string.IsNullOrWhiteSpace(Text(value))){warnings.Add("Brak ilości.");return null;}
        var text=Text(value).Trim();
        if(decimal.TryParse(text.Replace(',','.'),NumberStyles.AllowLeadingSign|NumberStyles.AllowDecimalPoint|NumberStyles.AllowExponent,Inv,out var qty)&&qty>=0&&qty==decimal.Truncate(qty))return qty.ToString("0",Inv);
        warnings.Add("Ilość nie jest nieujemną liczbą całkowitą.");return null;
    }
    private static (string Code,string Market) Vendor(string raw,List<string> warnings)
    {
        var text=raw.Trim();if(text.Length==0){warnings.Add("Brak konta Vendor.");return("","");}
        var m=Regex.Match(text,@"^([A-Za-z0-9]+)\s*\(\s*([A-Za-z]{2})\s*\)$",RegexOptions.CultureInvariant);
        if(m.Success){var market=m.Groups[2].Value.ToUpperInvariant();if(market=="GB")market="UK";if(market is not ("DE" or "FR" or "BE" or "SE" or "NL" or "PL" or "UK" or "ES" or "IT"))warnings.Add("Nieznany rynek konta Vendor.");return(m.Groups[1].Value.ToUpperInvariant(),market);}
        if(Regex.IsMatch(text,@"^[A-Za-z0-9]+$")){warnings.Add("Brak jawnego rynku konta Vendor.");return(text.ToUpperInvariant(),"");}
        warnings.Add("Niejednoznaczny zapis konta Vendor.");return("","");
    }
    private static List<BlgRow> Parse(byte[] bytes)
    {
        using(var z=new ZipArchive(new MemoryStream(bytes,false),ZipArchiveMode.Read))
            if(z.Entries.Count>4000||z.Entries.Sum(x=>x.Length)>300L*1024*1024||!z.Entries.Any(x=>x.FullName=="xl/workbook.xml"))throw new InvalidDataException("Nieobsługiwany lub zbyt duży plik XLSX.");
        using var reader=ExcelReaderFactory.CreateOpenXmlReader(new MemoryStream(bytes,false));
        do
        {
            if(!string.Equals(reader.Name.Trim(),"Zwroty Amazon",StringComparison.OrdinalIgnoreCase))continue;
            if(!reader.Read()||reader.FieldCount>512)throw new InvalidDataException("Nieprawidłowy arkusz Zwroty Amazon.");
            var map=Enumerable.Range(0,reader.FieldCount).GroupBy(i=>Text(reader.GetValue(i)).Trim(),StringComparer.OrdinalIgnoreCase).ToDictionary(g=>g.Key,g=>g.ToArray(),StringComparer.OrdinalIgnoreCase);
            var missing=Headers.Where(h=>!map.ContainsKey(h)||map[h].Length!=1).ToArray();
            if(missing.Length>0)throw new InvalidDataException("Brakujące lub powtórzone nagłówki: "+string.Join(", ",missing));
            var indexes=Headers.Select(h=>map[h][0]).ToArray();var rows=new List<BlgRow>();long rowNo=1;
            while(reader.Read())
            {
                if(++rowNo>MaxRows+1)throw new InvalidDataException("Przekroczono limit wierszy.");
                var values=indexes.Select(i=>i<reader.FieldCount?reader.GetValue(i):null).ToArray();
                if(values.All(v=>string.IsNullOrWhiteSpace(Text(v))))continue;
                if(values.Any(v=>Text(v).Length>20000))throw new InvalidDataException($"Zbyt długa komórka w wierszu {rowNo}.");
                var warnings=new List<string>();var date=Date(values[0],warnings);if(date is null&&!warnings.Contains("Nie rozpoznano daty."))warnings.Add("Brak daty.");
                var tracking=IdText(values[1],reader.GetNumberFormatString(indexes[1]),warnings,Headers[1]);
                var vret=IdText(values[2],reader.GetNumberFormatString(indexes[2]),warnings,Headers[2]).ToUpperInvariant();
                if(tracking.Length==0&&vret.Length==0)warnings.Add("Brak numeru zwrotu/listu i VRET.");
                if(vret.Length>0&&!vret.StartsWith("VRET",StringComparison.Ordinal))warnings.Add("Nietypowy format VRET.");
                var vendorRaw=Text(values[4]).Trim();var vendor=Vendor(vendorRaw,warnings);
                var po=IdText(values[5],reader.GetNumberFormatString(indexes[5]),warnings,Headers[5]);
                var product=Text(values[6]).Trim();if(product.Length==0)warnings.Add("Brak produktu.");
                var qty=Quantity(values[7],warnings);var status=Text(values[8]).Trim();
                // Preserve all 19 original values and the cell type/number format. Formula results are cached, not recalculated.
                var raw=JsonSerializer.Serialize(Headers.Select((h,i)=>new{Header=h,Value=Text(values[i]),Type=values[i]?.GetType().Name??"null",Format=reader.GetNumberFormatString(indexes[i])}));
                rows.Add(new(rowNo,date,tracking,vret,vendorRaw,vendor.Code,vendor.Market,po,product,qty,status,raw,JsonSerializer.Serialize(warnings),warnings.Count>0));
            }
            if(rows.Count==0)throw new InvalidDataException("Arkusz nie zawiera danych. Poprzedni import pozostaje aktywny.");
            return rows;
        }while(reader.NextResult());
        throw new InvalidDataException("Nie znaleziono arkusza 'Zwroty Amazon'.");
    }
    public BlgImportResult ImportLocal(string fileName)
    {
        if(!IsWorkbook(fileName)||!ListLocalFiles().Contains(fileName,StringComparer.Ordinal))throw new InvalidOperationException("Wybierz istniejący XLSX z folderu importu BLG.");
        var path=Path.Combine(EnsureDirectory(),fileName);ArcDatabaseService.RejectLinks(path);byte[] bytes;
        using(var fs=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
        {if(fs.Length<=0||fs.Length>MaxBytes)throw new InvalidDataException("Limit pliku: 50 MB.");bytes=new byte[(int)fs.Length];fs.ReadExactly(bytes);if(fs.ReadByte()!=-1)throw new IOException("Plik zmienił się podczas odczytu.");}
        var hash=Convert.ToHexString(SHA256.HashData(bytes));lock(gate)
        {
            using var c=Open();using(var read=c.BeginTransaction(deferred:true))
            {BlgImport? old;using(var cmd=Cmd(c,read,"SELECT "+ImportCols+" FROM BlgReturnImports WHERE Sha256=$hash;",("$hash",hash)))using(var r=cmd.ExecuteReader())old=r.Read()?ReadImport(r):null;read.Commit();if(old is not null)return new(old,true);}
            var rows=Parse(bytes);var now=DateTimeOffset.UtcNow.ToString("O",Inv);var review=rows.Count(x=>x.Review);
            using var tx=c.BeginTransaction();using(var cmd=Cmd(c,tx,"INSERT INTO BlgReturnImports(FileName,Sha256,ImportedUtc,SheetName,RowCount,ReviewCount) VALUES($f,$h,$t,'Zwroty Amazon',$n,$r);",("$f",fileName),("$h",hash),("$t",now),("$n",rows.Count),("$r",review)))cmd.ExecuteNonQuery();
            long id;using(var cmd=Cmd(c,tx,"SELECT last_insert_rowid();"))id=Convert.ToInt64(cmd.ExecuteScalar());
            using(var cmd=Cmd(c,tx,"""
                INSERT INTO BlgReturnRows(ImportId,RowNumber,ReturnDate,Tracking,Vret,VendorRaw,VendorCode,Market,PurchaseOrder,Product,Quantity,WorkStatus,RawJson,WarningsJson,NeedsReview,SearchText)
                VALUES($id,$row,$date,$tracking,$vret,$vendor,$code,$market,$po,$product,$qty,$status,$raw,$warnings,$review,$search);
                """))
            {
                string[] names=["$id","$row","$date","$tracking","$vret","$vendor","$code","$market","$po","$product","$qty","$status","$raw","$warnings","$review","$search"];
                foreach(var name in names)cmd.Parameters.AddWithValue(name,DBNull.Value);
                foreach(var row in rows)
                {object?[] vals=[id,row.RowNumber,row.Date,row.Tracking,row.Vret,row.VendorRaw,row.VendorCode,row.Market,row.PO,row.Product,row.Quantity,row.Status,row.RawJson,row.WarningsJson,row.Review?1:0,string.Join("\n",row.Tracking,row.Vret,row.VendorRaw,row.PO,row.Product,row.Status).ToUpperInvariant()];for(int i=0;i<names.Length;i++)cmd.Parameters[names[i]].Value=vals[i]??DBNull.Value;cmd.ExecuteNonQuery();}
            }
            tx.Commit();return new(new(id,fileName,now,"Zwroty Amazon",rows.Count,review),false);
        }
    }
    public BlgPage Read(string search,string year,bool reviewOnly,int offset)
    {
        using var c=Open();using var tx=c.BeginTransaction(deferred:true);var history=new List<BlgImport>();
        using(var cmd=Cmd(c,tx,"SELECT "+ImportCols+" FROM BlgReturnImports ORDER BY Id DESC LIMIT 30;"))using(var r=cmd.ExecuteReader())while(r.Read())history.Add(ReadImport(r));
        var active=history.FirstOrDefault();if(active is null){tx.Commit();return new(null,0,[],history);}
        if(year!=""&&year!="unknown"&&(!int.TryParse(year,out var y)||y<1900||y>9999))throw new ArgumentException("Nieprawidłowy rok.");
        const string where=" WHERE ImportId=$id AND ($q='' OR instr(SearchText,$q)>0) AND ($year='' OR ($year='unknown' AND ReturnDate IS NULL) OR substr(ReturnDate,1,4)=$year) AND ($review=0 OR NeedsReview=1)";
        var q=(search??"").Trim().ToUpperInvariant();int total;
        using(var cmd=Cmd(c,tx,"SELECT count(*) FROM BlgReturnRows"+where,("$id",active.Id),("$q",q),("$year",year),("$review",reviewOnly?1:0)))total=Convert.ToInt32(cmd.ExecuteScalar());
        var rows=new List<BlgRow>();using(var cmd=Cmd(c,tx,"SELECT "+RowCols+" FROM BlgReturnRows"+where+" ORDER BY RowNumber LIMIT 50 OFFSET $offset;",("$id",active.Id),("$q",q),("$year",year),("$review",reviewOnly?1:0),("$offset",Math.Max(0,offset))))using(var r=cmd.ExecuteReader())while(r.Read())rows.Add(ReadRow(r));
        tx.Commit();return new(active,total,rows,history);
    }
}
