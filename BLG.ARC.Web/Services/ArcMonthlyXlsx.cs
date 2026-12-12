using System.IO.Compression;
using System.Xml;
using System.Globalization;
using System.Text;
namespace BLG.ARC.Web.Services;
public static class ArcMonthlyXlsx
{
    public static byte[] Export(IEnumerable<MonthlyActivity> activity,IEnumerable<FinanceEntry> finance)
    {
        using var buffer=new MemoryStream();
        using(var z=new ZipArchive(buffer,ZipArchiveMode.Create,true)){
            void Text(string path,string content){using var stream=z.CreateEntry(path).Open();using var w=new StreamWriter(stream,new UTF8Encoding(false));w.Write(content);}
            Text("[Content_Types].xml","""<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/worksheets/sheet2.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/></Types>""");
            Text("_rels/.rels","""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            Text("xl/workbook.xml","""<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Operacje" sheetId="1" r:id="rId1"/><sheet name="Finanse wg waluty" sheetId="2" r:id="rId2"/></sheets></workbook>""");
            Text("xl/_rels/workbook.xml.rels","""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet2.xml"/></Relationships>""");
            void Sheet(string path,object?[] header,IEnumerable<object?[]> data){const string ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";using var stream=z.CreateEntry(path).Open();using var x=XmlWriter.Create(stream,new XmlWriterSettings{Encoding=new UTF8Encoding(false),CloseOutput=false});x.WriteStartDocument();x.WriteStartElement("worksheet",ns);x.WriteStartElement("sheetData",ns);int row=0;foreach(var values in data.Prepend(header)){x.WriteStartElement("row",ns);x.WriteAttributeString("r",(++row).ToString(CultureInfo.InvariantCulture));for(int i=0;i<values.Length;i++){x.WriteStartElement("c",ns);x.WriteAttributeString("r",((char)('A'+i)).ToString()+row.ToString(CultureInfo.InvariantCulture));if(values[i] is decimal or long or int){x.WriteElementString("v",ns,Convert.ToString(values[i],CultureInfo.InvariantCulture));}else{x.WriteAttributeString("t","inlineStr");x.WriteStartElement("is",ns);x.WriteStartElement("t",ns);x.WriteAttributeString("xml","space","http://www.w3.org/XML/1998/namespace","preserve");x.WriteString(Convert.ToString(values[i],CultureInfo.InvariantCulture)??"");x.WriteEndElement();x.WriteEndElement();}x.WriteEndElement();}x.WriteEndElement();}x.WriteEndElement();x.WriteEndElement();x.WriteEndDocument();}
            Sheet("xl/worksheets/sheet1.xml",["Data","Rynek","Przyjęcia","Odebrane sztuki","Korekty zarejestrowane","Utworzone DISPUTE"],activity.Select(a=>new object?[]{a.Date,a.Market,a.Receipts,a.Units,a.Corrections,a.Disputes}));
            Sheet("xl/worksheets/sheet2.xml",["Waluta","Rodzaj","Liczba dokumentów","Wartość"],finance.GroupBy(x=>(x.Currency,x.Kind)).Select(g=>new object?[]{g.Key.Currency,g.Key.Kind,g.LongCount(),g.Sum(x=>x.Amount)}));
        }return buffer.ToArray();
    }
}
