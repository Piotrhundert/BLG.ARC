"""SQLite checks, synthetic fixtures only. Run from solution root with Python 3.11+.
Does not execute C#/Razor or replace Visual Studio tests."""
from pathlib import Path
import sqlite3,re,json,sys
root=Path(sys.argv[1]) if len(sys.argv)>1 else Path.cwd()
web=root/'BLG.ARC.Web';schema=(web/'Persistence/ArcSchema.cs').read_text(encoding='utf-8-sig')
migrations=[m[2] for m in re.finditer(r'public const string (\w+) = """\n(.*?)\n\s*""";',schema,re.S)]
c=sqlite3.connect(':memory:');c.execute('pragma foreign_keys=on');c.row_factory=sqlite3.Row
for m in migrations[:9]:c.executescript(m)
assert c.execute('pragma user_version').fetchone()[0]==9
now='2026-12-10T12:00:00Z';c.execute("INSERT INTO RegisterSyncRuns(SourceCheckedAt,SavedUtc,ImportCount,PendingImports,UnassignedRows,ProfileCount,NewCount,ChangedCount,UnchangedCount,IssuesJson) VALUES(?,?,3,0,0,4,4,0,0,'[]')",(now,now))
def profile(n,track,market='DE',vret=None):
 vret=vret or f'VRET-TEST-{n}';fields={'TrackingNumber':track,'EAN':'0000000000012','Product':'TEST PRODUCT','PurchaseOrder':f'PO-{n}','Quantity':'2','ShipmentRequestId':vret}
 j=json.dumps({'Tracking':[{'TrackingId':track}],'Items':[{'ImportId':1,'Rows':[{'Fields':fields}]}]})
 cur=c.execute("INSERT INTO ReturnRegister(VendorCode,ReturnId,Vret,Market,SourceStatus,QuantityStatus,Declared,Items,TrackingCount,SearchText,SourceHash,CreatedUtc,SourceChangedUtc,LastSeenSyncId) VALUES('TEST',?,?,?,?, 'Zgodne','2','2',1,?,?,?, ?,1)",(str(n),vret,market,'Powiązany',track+' TEST PRODUCT','a'*64,now,now))
 rid=cur.lastrowid
 snap=c.execute("INSERT INTO RegisterSnapshots(RegisterId,SyncId,SourceHash,SavedUtc,ProfileJson) VALUES(?,1,?,?,?)",(rid,'a'*64,now,j)).lastrowid
 cid=c.execute('SELECT Id FROM OperationalCases WHERE RegisterId=?',(rid,)).fetchone()[0]
 return rid,snap,cid
r1,s1,k1=profile(1,'TR-1');r2,s2,k2=profile(2,'TR-2');r3,s3,k3=profile(3,'TR-3');r4,s4,k4=profile(4,'TR-4')
def receipt(track,rid=None,snap=None,vret='',qty=2,po=''):
 w=c.execute('INSERT INTO WarehouseReceipts(RequestId,Tracking,RegisterId,SnapshotId,Vret,SavedUtc,SourceStatus,Note) VALUES(?,?,?,?,?,?,?,\'\')',(f'REQ-{c.execute("SELECT count(*) FROM WarehouseReceipts").fetchone()[0]+1}',track,rid,snap,vret,now,'TEST')).lastrowid
 c.execute("INSERT INTO WarehouseReceiptLines(ReceiptId,Ean,Product,MaterialCode,PurchaseOrder,Expected,Received,Condition) VALUES(?,'0000000000012','TEST PRODUCT','TEST',?,NULL,?,'Kompletny')",(w,po,qty));return w
w2=receipt('TR-2');w3=receipt('TR-3',r3,s3,'VRET-TEST-3',1,'PO-3')
def excel_import(sha):return c.execute("INSERT INTO BlgReturnImports(FileName,Sha256,ImportedUtc,SheetName,RowCount,ReviewCount) VALUES('test.xlsx',?,?,'Zwroty Amazon',1,0)",(sha,now)).lastrowid
def excel_row(imp,tracking,vret='',vendor='',market='',po='',qty='2'):
 return c.execute("INSERT INTO BlgReturnRows(ImportId,RowNumber,ReturnDate,Tracking,Vret,VendorRaw,VendorCode,Market,PurchaseOrder,Product,Quantity,WorkStatus,RawJson,WarningsJson,NeedsReview,SearchText) VALUES(?,2,'2026-12-10',?,?,?,?,?,?, 'TEST PRODUCT',?,'TEST','[]','[]',0,?)",(imp,tracking,vret,vendor,vendor,market,po,qty,tracking+' TEST PRODUCT')).lastrowid
ex=excel_import('b'*64);excel_row(ex,'TR-4','VRET-TEST-4','TEST','DE','PO-4')
c.commit();before={t:[tuple(x) for x in c.execute('SELECT * FROM '+t)] for t in ['WarehouseReceipts','WarehouseReceiptLines','ReturnRegister','RegisterSnapshots','BlgReturnRows','BlgReturnImports']}
for i,m in enumerate(migrations[9:],10):
 c.executescript(m);assert c.execute('pragma user_version').fetchone()[0]==i
 assert c.execute('pragma foreign_key_check').fetchall()==[]
 assert c.execute('SELECT count(*) FROM OperationalQueue').fetchone()[0]==5
 for t,old in before.items():assert [tuple(x) for x in c.execute('SELECT * FROM '+t)]==old,t
 print('OK migration',i)
assert c.execute('pragma user_version').fetchone()[0]==14

def state(k):return c.execute('SELECT EffectiveStage FROM OperationalQueue WHERE CaseId=?',(k,)).fetchone()[0]
def duplicate(sql,params):
 try:c.execute(sql,params)
 except sqlite3.IntegrityError:return
 raise AssertionError('Expected uniqueness rejection')
assert state(k1)=='NewVendor',state(k1)
assert state(k2)=='CandidateShadow',state(k2)
assert state(k3)=='Review',state(k3)
assert state(k4)=='Review',state(k4)
print('OK queues: new, candidate, receipt, Excel')
c.execute('INSERT INTO OperationalVendorTransfers VALUES(?,?,?)',(k1,s1,now));assert state(k1)=='WaitingReceipt'
duplicate('INSERT INTO OperationalVendorTransfers VALUES(?,?,?)',(k1,s1,now))
w1=receipt('TR-1',r1,s1,'VRET-TEST-1',2,'PO-1');assert state(k1)=='Review';assert c.execute('SELECT Received FROM OperationalQueue WHERE CaseId=?',(k1,)).fetchone()[0]==2
print('OK transfer and physical receipt')
# Confirm temporary link without altering physical record (SQL equivalent only).
old=c.execute('SELECT CaseId FROM OperationalReceiptLinks WHERE ReceiptId=?',(w2,)).fetchone()[0]
assert c.execute('SELECT CandidateCaseId FROM OperationalPendingVendorLinks WHERE Source=\'ARC\' AND SourceId=?',(w2,)).fetchone()[0]==k2
c.execute('UPDATE OperationalReceiptLinks SET CaseId=? WHERE ReceiptId=?',(k2,w2));c.execute('UPDATE OperationalCases SET SupersededByCaseId=? WHERE Id=?',(k2,old));assert c.execute('SELECT count(*) FROM OperationalQueue WHERE CaseId=?',(old,)).fetchone()[0]==0
assert state(k2)=='Review';print('OK temporary case superseded, actual receipt preserved')
# Dispute and correction lifecycle are checked at SQL storage/read-model layer, not C# business validation.
c.execute("INSERT INTO OperationalDisputes(CaseId,SnapshotId,Market,VendorCode,CreatedUtc,Evidence,Note,UpdatedUtc) VALUES(?,?,'DE','TEST',?,'{}','TEST',?)",(k3,s3,now,now));assert state(k3)=='DisputePending'
duplicate("INSERT INTO OperationalDisputes(CaseId,SnapshotId,Market,VendorCode,CreatedUtc,Evidence,Note,UpdatedUtc) VALUES(?,?,'DE','TEST',?,'{}','TEST',?)",(k3,s3,now,now))
c.execute("UPDATE OperationalDisputes SET Status='Sent',Number='D-TEST' WHERE CaseId=?",(k3,));assert state(k3)=='DisputeSent';c.execute("UPDATE OperationalDisputes SET Status='Closed' WHERE CaseId=?",(k3,));assert state(k3)=='Review'
print('OK DISPUTE states and unique open claim')
def correction(case,snap,w,imp):
 c.execute("INSERT INTO OperationalCorrections(CaseId,SnapshotId,Market,VendorCode,Fingerprint,LastReceipt,ExcelImportId,PreparedUtc,Evidence) VALUES(?,?,'DE','TEST','TEST',?,?,?,'{}')",(case,snap,w,imp,now))
correction(k1,s1,w1,ex);assert state(k1)=='CorrectionReady',state(k1)
# A stale receipt invalidates the queue; no silent double receipt.
w1b=receipt('TR-1',r1,s1,'VRET-TEST-1',1,'PO-1');assert state(k1)=='Review'
assert c.execute('SELECT Received FROM OperationalQueue WHERE CaseId=?',(k1,)).fetchone()[0]==3
c.execute('UPDATE OperationalCorrections SET LastReceipt=? WHERE CaseId=?',(w1b,k1));assert state(k1)=='CorrectionReady'
# Additional Excel snapshot invalidates preparation.
ex2=excel_import('c'*64);excel_row(ex2,'TR-4','VRET-TEST-4','TEST','DE','PO-4');assert state(k1)=='Review';c.execute('UPDATE OperationalCorrections SET ExcelImportId=? WHERE CaseId=?',(ex2,k1));assert state(k1)=='CorrectionReady'
c.execute("UPDATE OperationalCorrections SET Number='K-TEST',IssuedUtc=? WHERE CaseId=?",(now,k1));assert state(k1)=='CorrectionIssued'
w1c=receipt('TR-1',r1,s1,'VRET-TEST-1',1,'PO-1');assert state(k1)=='PostCorrectionReview';print('OK correction queue invalidation and post-issue review')
# Same tracking + Excel rows: remain blocked until explicit reconciliation, no sum.
w4=receipt('TR-4',r4,s4,'VRET-TEST-4',2,'PO-4');correction(k4,s4,w4,ex2);assert state(k4)=='Review'
c.execute("INSERT INTO OperationalExcelReconciliations VALUES(?,?,?,?,?,?,?)",(k4,s4,w4,ex2,1,now,'{}'));assert state(k4)=='CorrectionReady'
duplicate("UPDATE OperationalCorrections SET Number='K-TEST',IssuedUtc=? WHERE CaseId=?",(now,k4))
assert c.execute("SELECT Received FROM OperationalQueue WHERE CaseId=?",(k4,)).fetchone()[0]==2
print('OK Excel/ARC overlap reconciliation and duplicate correction number')
# Source projection retains source row granularity; no addition of Excel and ARC.
blg=(web/'Services/BlgOperationalRegisterService.cs').read_text(encoding='utf-8-sig');projection=re.search(r'ProjectionSql="""(.*?)""";',blg,re.S)[1];flt=re.search(r'FilterSql="""(.*?)""";',blg,re.S)[1]
params={'source':'','year':'','pending':0,'dispute':0,'review':0,'q':''};out=c.execute(projection+' SELECT * FROM entries '+flt,params).fetchall();assert len(out)==c.execute('SELECT count(*) FROM WarehouseReceiptLines').fetchone()[0]+1
assert any(x['Source']=='ARC' and x['Status']=='Korekta wystawiona – nowe dane do wyjaśnienia' for x in out);assert all(x['Received'] is None for x in out if x['Source']=='Excel');assert all(x['ExcelQuantity'] is None for x in out if x['Source']=='ARC')
assert c.execute('pragma integrity_check').fetchone()[0]=='ok';assert c.execute('pragma foreign_key_check').fetchall()==[]
print('OK BLG projection, integrity and foreign keys')
# Empty database migration check.
e=sqlite3.connect(':memory:');e.execute('pragma foreign_keys=on');[e.executescript(m) for m in migrations];assert e.execute('SELECT count(*) FROM OperationalQueue').fetchone()[0]==0;assert e.execute('pragma integrity_check').fetchone()[0]=='ok';print('OK new empty database')
