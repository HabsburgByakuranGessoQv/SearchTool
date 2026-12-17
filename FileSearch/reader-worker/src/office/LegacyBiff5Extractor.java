import java.io.BufferedInputStream;
import java.io.File;
import java.io.FilterInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.RandomAccessFile;
import java.util.HashMap;
import java.util.HashSet;
import org.apache.poi.hssf.record.BOFRecord;
import org.apache.poi.hssf.record.CodepageRecord;
import org.apache.poi.hssf.record.OldLabelRecord;
import org.apache.poi.hssf.record.OldSheetRecord;
import org.apache.poi.hssf.record.NumberRecord;
import org.apache.poi.hssf.record.RKRecord;
import org.apache.poi.hssf.record.MulRKRecord;
import org.apache.poi.hssf.record.FormulaRecord;
import org.apache.poi.hssf.record.OldStringRecord;
import org.apache.poi.hssf.record.StringRecord;
import org.apache.poi.hssf.record.RecordInputStream;
import org.apache.poi.poifs.filesystem.POIFSFileSystem;
import org.apache.poi.ss.usermodel.CellType;
import org.apache.poi.ss.usermodel.FormulaError;
import org.apache.poi.ss.util.CellReference;

/** Reads legacy cell values and selected saved formula results without calculating formulas. */
final class LegacyBiff5Extractor {
    interface Sink {
        void emit(String text,String location) throws Exception;
        void alternatives(String raw,String displayed,String location) throws Exception;
    }
    private static final class PositionInput extends FilterInputStream {
        private long position,mark=-1;
        PositionInput(InputStream source) { super(new BufferedInputStream(source)); }
        @Override public int read() throws IOException { int value=in.read();if(value>=0)position++;return value; }
        @Override public int read(byte[] bytes,int offset,int length) throws IOException { int n=in.read(bytes,offset,length);if(n>0)position+=n;return n; }
        @Override public long skip(long count) throws IOException { long n=in.skip(count);position+=n;return n; }
        @Override public synchronized void mark(int limit) { in.mark(limit);mark=position; }
        @Override public synchronized void reset() throws IOException { if(mark<0)throw new IOException("Unknown stream mark");in.reset();position=mark; }
    }
    static void read(File input,Sink sink) throws Exception {
        boolean volume=input.getPath().regionMatches(true,0,"\\\\?\\Volume{",0,11);
        try(RandomAccessFile source=volume?new RandomAccessFile(input,"r"):null;
            POIFSFileSystem file=source==null?new POIFSFileSystem(input,true):new POIFSFileSystem(source.getChannel(),true,false)) {
            LegacyXlsProtection.verify(file);
            var root=file.getRoot();
            if(!root.hasEntry("Book")||root.hasEntry("Workbook"))throw new IOException("Not a legacy workbook stream");
            try(var stream=new PositionInput(root.createDocumentInputStream("Book"))) {
                var records=new RecordInputStream(stream);var sheets=new HashMap<Long,String>();var names=new HashSet<String>();var seen=new HashSet<Long>();
                var formats=new LegacyBiff5Formats();
                CodepageRecord encoding=null;String worksheet=null,pendingString=null;boolean sheetSection=false;int workbookVersion=-1,sheetVersion=-1;
                while(records.hasNextRecord()) {
                    int sid=records.getNextSid();records.nextRecord();long offset=stream.position-4;
                    if(pendingString!=null) {
                        if(sid==0x207 && workbookVersion==sheetVersion && (workbookVersion==0x500 || workbookVersion==0x600)) {
                            String value;
                            if(workbookVersion==0x500) { var old=new OldStringRecord(records);old.setCodePage(encoding);value=old.getString(); }
                            else value=new StringRecord(records).getString();
                            sink.emit(value,pendingString);pendingString=null;
                            if(records.remaining()>0)records.readRemainder();
                            continue;
                        }
                        pendingString=null;
                    }
                    if(sid==0x42)encoding=new CodepageRecord(records);
                    else if(!sheetSection && sid==0xe0)formats.style(records.readRemainder(),workbookVersion);
                    else if(!sheetSection && sid==0x41e)formats.customFormat(records.readRemainder());
                    else if(!sheetSection && sid==0x22)formats.dateWindow(records.readRemainder());
                    else if(sid==0x85) {
                        if(sheetSection||sheets.size()>=1024)throw new IOException("Invalid worksheet index");
                        var entry=new OldSheetRecord(records);entry.setCodePage(encoding);
                        String name=entry.getSheetname();long start=Integer.toUnsignedLong(entry.getPositionOfBof());
                        if(name.isEmpty()||!names.add(name)||sheets.putIfAbsent(start,name)!=null)throw new IOException("Ambiguous worksheet index");
                    } else if(sid==0x809) {
                        var bof=new BOFRecord(records);
                        if(bof.getType()==BOFRecord.TYPE_WORKBOOK) { if(sheetSection||workbookVersion!=-1)throw new IOException("Unexpected workbook header");workbookVersion=bof.getVersion();worksheet=null; }
                        else {
                            sheetSection=true;String name=sheets.get(offset);
                            if(name==null||!seen.add(offset))throw new IOException("Worksheet position differs from index");
                            worksheet=bof.getType()==BOFRecord.TYPE_WORKSHEET?name:null;sheetVersion=bof.getVersion();
                        }
                    } else if(sid==0x204&&worksheet!=null) {
                        var cell=new OldLabelRecord(records);cell.setCodePage(encoding);
                        sink.emit(cell.getValue(),worksheet+" ! "+new CellReference(cell.getRow(),cell.getColumn()).formatAsString());
                    } else if(sid==0x203&&worksheet!=null) {
                        var cell=new NumberRecord(records);number(sink,formats,worksheet,cell.getRow(),cell.getColumn(),cell.getXFIndex()&0xffff,cell.getValue(),false);
                    } else if(sid==0x27e&&worksheet!=null) {
                        var cell=new RKRecord(records);number(sink,formats,worksheet,cell.getRow(),cell.getColumn(),cell.getXFIndex()&0xffff,cell.getRKNumber(),false);
                    } else if(sid==0xbd&&worksheet!=null) {
                        var cells=new MulRKRecord(records);int first=cells.getFirstColumn(),last=cells.getLastColumn(),count=cells.getNumColumns();
                        if(first<0||last>255||count!=last-first+1)throw new IOException("Invalid numeric cell range");
                        for(int i=0;i<count;i++)number(sink,formats,worksheet,cells.getRow(),first+i,cells.getXFAt(i)&0xffff,cells.getRKNumberAt(i),false);
                    } else if(sid==0x06&&worksheet!=null) {
                        var cell=new FormulaRecord(records);
                        int row=cell.getRow(),column=cell.getColumn();String location=location(worksheet,row,column)+"，公式保存的值";
                        if(cell.getCachedResultTypeEnum()==CellType.NUMERIC)number(sink,formats,worksheet,row,column,cell.getXFIndex()&0xffff,cell.getValue(),true);
                        else if(cell.getCachedResultTypeEnum()==CellType.BOOLEAN)sink.emit(Boolean.toString(cell.getCachedBooleanValue()),location);
                        else if(cell.getCachedResultTypeEnum()==CellType.ERROR && FormulaError.isValidCode(cell.getCachedErrorValue()))
                            sink.emit(FormulaError.forInt(cell.getCachedErrorValue()).getString(),location);
                        else if(cell.hasCachedResultString())pendingString=location;
                    } else if(sid==0x0a)worksheet=null;
                    if(records.remaining()>0)records.readRemainder();
                }
                if(sheets.isEmpty()||seen.size()!=sheets.size())throw new IOException("Incomplete worksheet index");
            }
        }
    }
    private static void number(Sink sink,LegacyBiff5Formats formats,String sheet,int row,int column,int xf,double value,boolean formula) throws Exception {
        if(!Double.isFinite(value))throw new IOException("Invalid numeric cell");
        String loc=location(sheet,row,column),raw=Double.toString(value),displayed=formats.displayed(value,xf);
        if(displayed==null||displayed.isEmpty()||displayed.equals(raw))sink.emit(raw,loc+(formula?"，公式保存的数值":"，保存的数值"));
        else sink.alternatives(raw,displayed,loc);
    }
    private static String location(String sheet,int row,int column) throws IOException {
        if(row<0||row>65535||column<0||column>255)throw new IOException("Invalid cell position");
        return sheet+" ! "+new CellReference(row,column).formatAsString();
    }
    private LegacyBiff5Extractor() {}
}
