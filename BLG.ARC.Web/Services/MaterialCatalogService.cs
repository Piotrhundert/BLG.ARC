using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using ExcelDataReader;
using Microsoft.Data.Sqlite;

namespace BLG.ARC.Web.Services;

public sealed record CatalogImport(long Id,string FileName,string ImportedUtc,string SheetName,int Rows,int Indexed,int Missing,int Invalid);
public sealed record CatalogRow(long RowNumber,string Code,string Name,string Brand,string RawBarcode,string? Barcode,string Status);
public sealed record CatalogPage(CatalogImport? Active,int Ambiguous,int Filtered,IReadOnlyList<CatalogRow> Rows,IReadOnlyList<CatalogImport> History);
public sealed record CatalogProductSearch(CatalogImport? Active,IReadOnlyList<CatalogRow> Rows,bool HasMore);
public sealed record CatalogImportResult(CatalogImport Import,bool Duplicate);
public sealed record MaterialMatch(string Ean,string Status,IReadOnlyList<CatalogRow> Candidates);
public sealed record MaterialMatchSet(CatalogImport? Active,IReadOnlyDictionary<string,MaterialMatch> Matches);

// Immutable per-file catalog snapshots. Only the newest successful distinct import is active.
// This does not update the source workbook, Vendor snapshots, quantities or work statuses.
public sealed class MaterialCatalogService(ArcDatabaseService database, ArcStorageService storage)
{
    public const int MaxBytes=25*1024*1024;
    private const int MaxRows=250000;
    private readonly object gate=new();
    private static readonly string[] Required=["symkar","opikar","kodkres"];
    private const string ImportColumns="Id,FileName,ImportedUtc,SheetName,RowCount,IndexedCount,MissingCount,InvalidCount";
    private const string RowColumns="RowNumber,MaterialCode,MaterialName,Brand,RawBarcode,Barcode,BarcodeStatus";
    private SqliteConnection Open()
    {
        var state=database.Read();if(!state.IsReady)throw new InvalidOperationException($"Baza niedostępna: {state.Error}");
        var c=new SqliteConnection(database.GetConnectionString());try{c.Open();return c;}catch{c.Dispose();throw;}
    }
    private static SqliteCommand Cmd(SqliteConnection c,SqliteTransaction tx,string sql,params (string Name,object? Value)[] ps)
    {
        var cmd=c.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;
        foreach(var p in ps)cmd.Parameters.AddWithValue(p.Name,p.Value??DBNull.Value);return cmd;
    }
    private static CatalogImport ReadImport(SqliteDataReader r)=>new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetInt32(4),r.GetInt32(5),r.GetInt32(6),r.GetInt32(7));
    private static CatalogRow ReadRow(SqliteDataReader r)=>new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.IsDBNull(5)?null:r.GetString(5),r.GetString(6));
    private static CatalogImport? Active(SqliteConnection c,SqliteTransaction tx)
    {using var cmd=Cmd(c,tx,"SELECT "+ImportColumns+" FROM MaterialCatalogImports ORDER BY Id DESC LIMIT 1;");using var r=cmd.ExecuteReader();return r.Read()?ReadImport(r):null;}
    private static string Text(object? value)=>value switch
    {
        null=>"", string s=>s.Trim(), double d=>d.ToString("0.#################",CultureInfo.InvariantCulture),
        _=>Convert.ToString(value,CultureInfo.InvariantCulture)?.Trim()??""
    };
    // Exact barcode text. No guessed leading zeros, no fuzzy matching or truncation.
    public static string? Barcode(string? value)
    {
        var s=(value??"").Trim();return (s.Length is 8 or 12 or 13 or 14)&&s.All(ch=>ch is >= '0' and <= '9')?s:null;
    }
    private static string Cell(IExcelDataReader r,int i)=>i<0||i>=r.FieldCount?"":Text(r.GetValue(i));
    private static string BarcodeCell(IExcelDataReader r,int i)
    {
        var text=Cell(r,i);if(i>=0&&i<r.FieldCount&&r.GetValue(i) is double d && d>=0 && d==Math.Truncate(d))
        {
            var fmt=r.GetNumberFormatString(i);if(fmt is not null&&(fmt.Length is 8 or 12 or 13 or 14)&&fmt.All(ch=>ch=='0'))text=text.PadLeft(fmt.Length,'0');
        }
        return text;
    }
    private static void CheckWorkbook(byte[] bytes)
    {
        // Bound decompressed size before handing over to ExcelDataReader.
        using var stream=new MemoryStream(bytes,false);using var zip=new ZipArchive(stream,ZipArchiveMode.Read);
        if(zip.Entries.Count>2000||zip.Entries.Sum(x=>x.Length)>200L*1024*1024||!zip.Entries.Any(x=>x.FullName=="xl/workbook.xml"))
            throw new InvalidDataException("Nieobsługiwany lub zbyt duży plik XLSX.");
    }
    private static (string Sheet,List<CatalogRow> Rows) Parse(byte[] bytes)
    {
        CheckWorkbook(bytes);
        using var stream=new MemoryStream(bytes,false);using var reader=ExcelReaderFactory.CreateOpenXmlReader(stream);
        string? selected=null;var rows=new List<CatalogRow>();int scanned=0;
        do
        {
            if(!reader.Read())continue;
            if(reader.FieldCount>512)throw new InvalidDataException("Za dużo kolumn.");
            var headers=Enumerable.Range(0,reader.FieldCount).GroupBy(i=>Cell(reader,i).ToLowerInvariant()).ToDictionary(g=>g.Key,g=>g.ToArray());
            if(!Required.All(headers.ContainsKey))continue;
            if(selected is not null)throw new InvalidDataException("Więcej niż jeden arkusz z nagłówkami kartoteki. Pozostaw jeden właściwy arkusz.");
            if(Required.Any(x=>headers[x].Length!=1)||(headers.GetValueOrDefault("marka")?.Length??0)>1)throw new InvalidDataException("Powtarzające się nagłówki kartoteki.");
            selected=reader.Name;
            var codeIndex=headers["symkar"][0];var nameIndex=headers["opikar"][0];var barcodeIndex=headers["kodkres"][0];var brandIndex=headers.GetValueOrDefault("marka")?.FirstOrDefault()??-1;
            long rowNo=1;
            while(reader.Read())
            {
                rowNo++;if(++scanned>MaxRows)throw new InvalidDataException("Przekroczono limit wierszy kartoteki.");
                var code=Cell(reader,codeIndex);var name=Cell(reader,nameIndex);var raw=BarcodeCell(reader,barcodeIndex);var brand=Cell(reader,brandIndex);
                if(code.Length+name.Length+raw.Length+brand.Length==0)continue;
                if(new[]{code,name,raw,brand}.Any(x=>x.Length>4000))throw new InvalidDataException($"Zbyt długa wartość w wierszu {rowNo}.");
                var barcode=Barcode(raw);var status=raw.Length==0?"Brak":barcode is null||code.Length==0?"Nieprawidłowy":"OK";
                rows.Add(new(rowNo,code,name,brand,raw,status=="OK"?barcode:null,status));
            }
        }while(reader.NextResult());
        if(selected is null)throw new InvalidDataException("Brak arkusza z nagłówkami symkar, opikar i kodkres w pierwszym wierszu.");
        if(rows.Count==0||!rows.Any(r=>r.Status=="OK"))throw new InvalidDataException("Kartoteka pusta lub nie zawiera żadnego możliwego dopasowania. Dotychczasowa wersja pozostaje aktywna.");
        return(selected,rows);
    }
    // ARC-012.1: local folder import. The workbook never travels via the Blazor circuit.
    public string ImportDirectory => storage.Active.Catalog;
    private string EnsureImportDirectory()
    {
        if(string.IsNullOrWhiteSpace(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)))
            throw new InvalidOperationException("Brak lokalnego katalogu użytkownika.");
        var path=ImportDirectory;
        database.ValidateStorageDirectory(path);
        Directory.CreateDirectory(path);
        ArcDatabaseService.RejectLinks(path);
        return path;
    }
    private static bool IsWorkbookName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name==Path.GetFileName(name) &&
        !name.StartsWith("~$",StringComparison.Ordinal) &&
        string.Equals(Path.GetExtension(name),".xlsx",StringComparison.OrdinalIgnoreCase);
    public IReadOnlyList<string> ListLocalFiles()
    {
        var path=EnsureImportDirectory();
        return Directory.EnumerateFiles(path,"*",new EnumerationOptions
            {RecurseSubdirectories=false,IgnoreInaccessible=false,AttributesToSkip=FileAttributes.ReparsePoint})
            .Select(Path.GetFileName).OfType<string>().Where(IsWorkbookName)
            .OrderBy(x=>x,StringComparer.OrdinalIgnoreCase).ToArray();
    }
    public CatalogImportResult ImportLocal(string fileName)
    {
        if(!IsWorkbookName(fileName) || !ListLocalFiles().Contains(fileName,StringComparer.Ordinal))
            throw new InvalidOperationException("Wybierz istniejący plik XLSX z folderu kartoteki.");
        var path=Path.Combine(EnsureImportDirectory(),fileName);
        ArcDatabaseService.RejectLinks(path);
        byte[] bytes;
        using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            var length=stream.Length;
            if(length<=0||length>MaxBytes)throw new InvalidDataException("Plik musi mieć od 1 bajtu do 25 MB.");
            bytes=new byte[(int)length];
            stream.ReadExactly(bytes);
            if(stream.ReadByte()!=-1)throw new IOException("Plik zmienił się podczas odczytu. Zamknij Excel i spróbuj ponownie.");
        }
        return Import(fileName,bytes);
    }
    public CatalogImportResult Import(string fileName,byte[] bytes)
    {
        if(bytes.Length==0||bytes.Length>MaxBytes||!string.Equals(Path.GetExtension(fileName),".xlsx",StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Wybierz plik XLSX do 25 MB.");
        fileName=Path.GetFileName(fileName);var hash=Convert.ToHexString(SHA256.HashData(bytes));
        lock(gate)
        {
            // Look up exact copies before parsing. Re-upload of an old version does not roll back the active catalog.
            using var c=Open();
            using(var read=c.BeginTransaction(deferred:true))
            {
                CatalogImport? previous;using(var cmd=Cmd(c,read,"SELECT "+ImportColumns+" FROM MaterialCatalogImports WHERE Sha256=$hash;",("$hash",hash)))using(var r=cmd.ExecuteReader())previous=r.Read()?ReadImport(r):null;
                read.Commit();if(previous is not null)return new(previous,true);
            }
            var parsed=Parse(bytes);var rows=parsed.Rows;int indexed=rows.Count(x=>x.Status=="OK"),missing=rows.Count(x=>x.Status=="Brak");var now=DateTimeOffset.UtcNow.ToString("O",CultureInfo.InvariantCulture);
            using var tx=c.BeginTransaction();
            using(var cmd=Cmd(c,tx,"""
                INSERT INTO MaterialCatalogImports(FileName,Sha256,ImportedUtc,SheetName,RowCount,IndexedCount,MissingCount,InvalidCount)
                VALUES($file,$hash,$now,$sheet,$rows,$ok,$missing,$bad);
                """,("$file",fileName),("$hash",hash),("$now",now),("$sheet",parsed.Sheet),("$rows",rows.Count),("$ok",indexed),("$missing",missing),("$bad",rows.Count-indexed-missing)))cmd.ExecuteNonQuery();
            long id;using(var cmd=Cmd(c,tx,"SELECT last_insert_rowid();"))id=Convert.ToInt64(cmd.ExecuteScalar());
            using(var cmd=Cmd(c,tx,"""
                INSERT INTO MaterialCatalogRows(ImportId,RowNumber,MaterialCode,MaterialName,Brand,RawBarcode,Barcode,BarcodeStatus,SearchText)
                VALUES($id,$row,$code,$name,$brand,$raw,$barcode,$status,$search);
                """,("$id",id),("$row",0),("$code",""),("$name",""),("$brand",""),("$raw",""),("$barcode",null),("$status",""),("$search","")))
            {
                foreach(var row in rows)
                {
                    cmd.Parameters["$row"].Value=row.RowNumber;cmd.Parameters["$code"].Value=row.Code;cmd.Parameters["$name"].Value=row.Name;cmd.Parameters["$brand"].Value=row.Brand;
                    cmd.Parameters["$raw"].Value=row.RawBarcode;cmd.Parameters["$barcode"].Value=(object?)row.Barcode??DBNull.Value;cmd.Parameters["$status"].Value=row.Status;
                    cmd.Parameters["$search"].Value=string.Join("\n",row.Code,row.Name,row.Brand,row.RawBarcode).ToUpperInvariant();cmd.ExecuteNonQuery();
                }
            }
            tx.Commit();return new(new(id,fileName,now,parsed.Sheet,rows.Count,indexed,missing,rows.Count-indexed-missing),false);
        }
    }
    public CatalogPage Read(string search,string status,int offset,int size=50)
    {
        if(status is not ("Wszystkie" or "OK" or "Brak" or "Nieprawidłowy" or "Niejednoznaczny"))throw new ArgumentException("Nieznany filtr.");
        using var c=Open();using var tx=c.BeginTransaction(deferred:true);var active=Active(c,tx);var history=new List<CatalogImport>();
        using(var cmd=Cmd(c,tx,"SELECT "+ImportColumns+" FROM MaterialCatalogImports ORDER BY Id DESC LIMIT 30;"))using(var r=cmd.ExecuteReader())while(r.Read())history.Add(ReadImport(r));
        if(active is null){tx.Commit();return new(null,0,0,[],history);}
        // Exact duplicates of one material code/name/brand are retained as source observations, not multiple candidates.
        const string ambiguous="SELECT Barcode FROM (SELECT DISTINCT Barcode,MaterialCode,MaterialName,Brand FROM MaterialCatalogRows WHERE ImportId=$id AND Barcode IS NOT NULL) GROUP BY Barcode HAVING COUNT(*)>1";
        int conflicts;using(var cmd=Cmd(c,tx,"SELECT count(*) FROM ("+ambiguous+");",("$id",active.Id)))conflicts=Convert.ToInt32(cmd.ExecuteScalar());
        var where=" WHERE ImportId=$id AND ($q='' OR instr(SearchText,$q)>0) AND ($status='Wszystkie' OR BarcodeStatus=$status OR ($status='Niejednoznaczny' AND Barcode IN ("+ambiguous+")))";
        var q=(search??"").Trim().ToUpperInvariant();int total;
        using(var cmd=Cmd(c,tx,"SELECT count(*) FROM MaterialCatalogRows"+where,("$id",active.Id),("$q",q),("$status",status)))total=Convert.ToInt32(cmd.ExecuteScalar());
        var rows=new List<CatalogRow>();using(var cmd=Cmd(c,tx,"SELECT "+RowColumns+" FROM MaterialCatalogRows"+where+" ORDER BY RowNumber LIMIT $size OFFSET $offset;",("$id",active.Id),("$q",q),("$status",status),("$size",Math.Clamp(size,1,100)),("$offset",Math.Max(0,offset))))using(var r=cmd.ExecuteReader())while(r.Read())rows.Add(ReadRow(r));
        tx.Commit();return new(active,conflicts,total,rows,history);
    }
    // Warehouse lookup: current catalog only, including products without a valid barcode.
    // SearchText was stored using invariant uppercase during catalog import.
    public CatalogProductSearch SearchProducts(string query)
    {
        var q=(query??"").Trim().ToUpperInvariant();
        if(q.Length<2||q.Length>250)throw new ArgumentException("Wpisz od 2 do 250 znaków nazwy lub indeksu.");
        var terms=q.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
        if(terms.Length>12)throw new ArgumentException("Wpisz krótszą nazwę (do 12 słów).");
        using var c=Open();using var tx=c.BeginTransaction(deferred:true);var active=Active(c,tx);
        if(active is null){tx.Commit();return new(null,[],false);}
        var filter=string.Join(" AND ",terms.Select((_,i)=>$"instr(SearchText,$t{i})>0"));
        using var cmd=Cmd(c,tx,"""
            SELECT MIN(RowNumber),MaterialCode,MaterialName,Brand,RawBarcode,Barcode,BarcodeStatus
            FROM MaterialCatalogRows
            WHERE ImportId=$id AND trim(MaterialName)<>'' AND
            """+" "+filter+" "+"""
             GROUP BY MaterialCode,MaterialName,Brand,RawBarcode,Barcode,BarcodeStatus
            ORDER BY MaterialName COLLATE NOCASE,MaterialCode,MIN(RowNumber)
            LIMIT 51;
            """,("$id",active.Id));
        for(int i=0;i<terms.Length;i++)cmd.Parameters.AddWithValue($"$t{i}",terms[i]);
        var rows=new List<CatalogRow>();using(var r=cmd.ExecuteReader())while(r.Read())rows.Add(ReadRow(r));
        tx.Commit();return new(active,rows.Take(50).ToArray(),rows.Count>50);
    }

    public MaterialMatchSet Match(IEnumerable<string> values)
    {
        var requested=values.Select(x=>(x??"").Trim()).Distinct(StringComparer.Ordinal).ToArray();
        using var c=Open();using var tx=c.BeginTransaction(deferred:true);var active=Active(c,tx);var matches=new Dictionary<string,MaterialMatch>(StringComparer.Ordinal);
        foreach(var raw in requested)
        {
            var barcode=Barcode(raw);var candidates=new List<CatalogRow>();
            if(active is not null&&barcode is not null)
            {
                using var cmd=Cmd(c,tx,"SELECT "+RowColumns+" FROM MaterialCatalogRows WHERE ImportId=$id AND Barcode=$barcode ORDER BY RowNumber;",("$id",active.Id),("$barcode",barcode));
                using var r=cmd.ExecuteReader();while(r.Read())candidates.Add(ReadRow(r));
            }
            var distinct=candidates.GroupBy(x=>(x.Code,x.Name,x.Brand)).Select(g=>g.First()).ToArray();
            var status=raw.Length==0?"Brak EAN":barcode is null?"Nieprawidłowy EAN":active is null?"Brak kartoteki":distinct.Length==0?"Brak dopasowania":distinct.Length==1?"Dopasowanie":"Niejednoznaczne";
            matches[raw]=new(raw,status,distinct);
        }
        tx.Commit();return new(active,matches);
    }
}
