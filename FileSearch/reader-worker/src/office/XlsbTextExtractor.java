import java.io.*;
import java.util.*;
import org.apache.poi.openxml4j.opc.*;
import org.apache.poi.openxml4j.util.ZipEntrySource;
import org.apache.poi.ss.usermodel.FormulaError;
import org.apache.poi.ss.util.CellReference;

/** Stored XLSB values only. No styles/date display, formula evaluation, macro or external-link loading. */
final class XlsbTextExtractor {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    private static final String REL="http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
    private record Sheet(String relationship,String name) {}
    private record Field(String kind,String text,String location) {}
    private final List<Field> fields=new ArrayList<>();
    private int characters,partBytes;

    static void read(File file,Sink sink) throws Exception {
        if(file.length()>64L*1024*1024)throw new XlsbRecords.LimitReached();
        var reader=new XlsbTextExtractor();
        try(var pkg=open(file)) {reader.workbook(pkg);}
        for(var field:reader.fields)sink.emit(field.kind(),field.text(),field.location());
    }
    private static OPCPackage open(File file) throws Exception {
        ZipEntrySource source=GuardedZipSource.open(file.getPath());
        try {
            var names=new HashSet<String>();var entries=source.getEntries();int count=0;
            while(entries.hasMoreElements()) {
                String name=entries.nextElement().getName();
                if(++count>1000 || name==null || name.isEmpty() || !names.add(name.toLowerCase(Locale.ROOT)))
                    throw new IOException("Ambiguous XLSB package entry");
            }
            return OPCPackage.open(source);
        } catch(Exception | Error failure) {try {source.close();}catch(Exception closing) {failure.addSuppressed(closing);}throw failure;}
    }
    private byte[] bytes(PackagePart part) throws IOException {
        if(part.getSize()>32*1024*1024)throw new XlsbRecords.LimitReached();
        byte[] bytes;try(var input=part.getInputStream()) {bytes=input.readNBytes(32*1024*1024+1);}
        if(bytes.length>32*1024*1024 || bytes.length>64*1024*1024-partBytes)throw new XlsbRecords.LimitReached();
        partBytes+=bytes.length;return bytes;
    }
    private static void type(PackagePart part,String expected) throws IOException {
        if(part==null || !expected.equals(part.getContentType()))throw new IOException("Unexpected XLSB part type");
    }
    private static PackagePart related(PackagePart parent,PackageRelationship relationship,String expected) throws Exception {
        if(relationship==null || relationship.getTargetMode()!=TargetMode.INTERNAL)throw new IOException("Missing or external XLSB relation");
        PackagePart part=parent.getRelatedPart(relationship);type(part,expected);return part;
    }
    private void workbook(OPCPackage pkg) throws Exception {
        var roots=pkg.getRelationshipsByType(REL+"officeDocument");
        if(roots.size()!=1 || roots.getRelationship(0).getTargetMode()!=TargetMode.INTERNAL)throw new IOException("Ambiguous XLSB workbook");
        var book=pkg.getPart(roots.getRelationship(0));type(book,"application/vnd.ms-excel.sheet.binary.macroEnabled.main");
        var sheets=new Workbook();XlsbRecords.read(new ByteArrayInputStream(bytes(book)),32*1024*1024,sheets::record);sheets.finish();
        var strings=new Strings();var sst=book.getRelationshipsByType(REL+"sharedStrings");
        if(sst.size()>1)throw new IOException("Ambiguous shared strings");
        if(sst.size()==1) {
            var part=related(book,sst.getRelationship(0),"application/vnd.ms-excel.sharedStrings");
            XlsbRecords.read(new ByteArrayInputStream(bytes(part)),32*1024*1024,strings::record);strings.finish();
        }
        var used=new HashSet<PackagePartName>();int ordinal=0;
        for(var sheet:sheets.sheets) {
            ++ordinal;var relation=book.getRelationship(sheet.relationship());
            if(relation==null || relation.getTargetMode()!=TargetMode.INTERNAL)throw new IOException("Missing or external worksheet");
            // Chartsheets and macro/dialog sheets are not ordinary cells; retain partial host coverage.
            if(!relation.getRelationshipType().equals(REL+"worksheet"))continue;
            var part=related(book,relation,"application/vnd.ms-excel.worksheet");
            if(!used.add(part.getPartName()))throw new IOException("Repeated XLSB worksheet source");
            var cells=new Cells(ordinal,strings.values);
            XlsbRecords.read(new ByteArrayInputStream(bytes(part)),32*1024*1024,cells::record);cells.finish();
        }
    }
    private static final class Workbook {
        final List<Sheet> sheets=new ArrayList<>();final Set<String> relationships=new HashSet<>(),names=new HashSet<>();
        final Set<Long> ids=new HashSet<>();boolean begun,ended,bundle,bundleSeen;
        void record(int id,byte[] data) throws Exception {
            var value=new XlsbRecords.Values(data);
            if(ended)throw new IOException("Records after workbook end");
            if(!begun) {if(id!=0x83)throw new IOException("Missing workbook begin");value.end();begun=true;return;}
            if(id==0x83)throw new IOException("Repeated workbook begin");
            if(id==0x84) {value.end();if(bundle)throw new IOException("Unclosed worksheet list");ended=true;return;}
            if(id==0x8f) {value.end();if(bundleSeen)throw new IOException("Repeated worksheet list");bundle=bundleSeen=true;return;}
            if(id==0x90) {value.end();if(!bundle)throw new IOException("Unexpected worksheet list end");bundle=false;return;}
            if(id!=0x9c)return;
            if(!bundle || sheets.size()>=512)throw new IOException("Invalid worksheet list");
            long state=value.uint32(),tab=value.uint32();String relationship=value.wide(256),name=value.wide(31);value.end();
            if(state>2 || tab==0 || tab>65535 || relationship.isBlank() || name.isBlank() ||
                name.chars().anyMatch(c->c<32 || c==127) || !ids.add(tab) || !relationships.add(relationship) || !names.add(name.toLowerCase(Locale.ROOT)))
                throw new IOException("Ambiguous worksheet identity");
            sheets.add(new Sheet(relationship,name));
        }
        void finish() throws IOException {if(!begun || !ended || !bundleSeen || sheets.isEmpty())throw new IOException("Incomplete XLSB workbook");}
    }
    private static final class Strings {
        final List<String> values=new ArrayList<>();boolean begun,ended;long unique;int characters;
        void record(int id,byte[] data) throws Exception {
            var value=new XlsbRecords.Values(data);
            if(ended)throw new IOException("Records after shared-string end");
            if(!begun) {
                if(id!=0x9f)throw new IOException("Missing shared-string begin");
                long count=value.uint32();unique=value.uint32();value.end();
                if(unique>100000 || unique>count)throw new XlsbRecords.LimitReached();begun=true;return;
            }
            if(id==0xa0) {value.end();ended=true;return;}
            if(id!=0x13)throw new IOException("Unsupported shared-string record");
            if(values.size()>=unique)throw new IOException("Too many shared strings");
            String text=XlsbRecords.rich(value);
            if(text!=null) {
                if(text.length()>2000000-characters)throw new XlsbRecords.LimitReached();
                characters+=text.length();
            }
            values.add(text); // Null preserves the index of an unsupported phonetic string.
        }
        void finish() throws IOException {if(!begun || !ended || values.size()!=unique)throw new IOException("Incomplete shared strings");}
    }
    private final class Cells {
        final int sheet;final List<String> strings;
        boolean begun,ended,inData,dataSeen,dataEnded;int row=-1,column=-1;
        Cells(int sheet,List<String> strings) {this.sheet=sheet;this.strings=strings;}
        void record(int id,byte[] data) throws Exception {
            var value=new XlsbRecords.Values(data);
            if(ended)throw new IOException("Records after worksheet end");
            if(!begun) {if(id!=0x81)throw new IOException("Missing worksheet begin");value.end();begun=true;return;}
            if(id==0x81)throw new IOException("Repeated worksheet begin");
            if(id==0x82) {value.end();if(inData)throw new IOException("Unclosed sheet data");ended=true;return;}
            if(id==0x91) {value.end();if(dataSeen)throw new IOException("Repeated sheet data");inData=dataSeen=true;return;}
            if(id==0x92) {value.end();if(!inData)throw new IOException("Unexpected sheet data end");inData=false;dataEnded=true;return;}
            if(id==0) {
                if(!inData || data.length<17)throw new IOException("Invalid worksheet row header");
                long next=value.uint32();
                if(next>1048575 || next<=row)throw new IOException("Invalid worksheet row");
                row=(int)next;column=-1;return;
            }
            if((id<1 || id>11) && id!=62) {
                if(inData)throw new IOException("Unsupported cell-data record");
                return; // Other worksheet scopes remain uninspected.
            }
            if(!inData || row<0)throw new IOException("Cell without a row");
            long next=value.uint32();value.skip(4);
            if(next>16383 || next<=column)throw new IOException("Duplicate or misordered worksheet cell");
            column=(int)next;String text=null;
            switch(id) {
                case 1 -> {}
                case 2 -> text=XlsbRecords.number(XlsbRecords.rk(value.uint32()));
                case 3,11 -> {int error=value.byteValue();try {text=FormulaError.forInt(error).getString();}
                    catch(IllegalArgumentException invalid) {throw new IOException("Unknown cell error",invalid);}}
                case 4,10 -> {int logical=value.byteValue();if(logical>1)throw new IOException("Invalid cell boolean");text=logical==1?"TRUE":"FALSE";}
                case 5,9 -> text=XlsbRecords.number(value.real());
                case 6,8 -> text=value.wide(32767);
                case 62 -> text=XlsbRecords.rich(value);
                case 7 -> {long index=value.uint32();if(index>=strings.size())throw new IOException("Missing shared string");text=strings.get((int)index);}
            }
            boolean formula=id>=8 && id<=11;
            if(formula)formulaTail(value);else if(id!=62 || text!=null)value.end();
            if(text!=null && !text.isEmpty())add(text,formula);
        }
        void finish() throws IOException {if(!begun || !ended || !dataSeen || !dataEnded)throw new IOException("Incomplete worksheet cells");}
        void add(String text,boolean formula) throws IOException {
            String location="XLSB / 工作表 "+sheet+" / "+CellReference.convertNumToColString(column)+(row+1)+" / "+(formula?"公式保存值":"保存值");
            if(fields.size()>=10000 || text.length()+location.length()>1000000-characters)throw new XlsbRecords.LimitReached();
            characters+=text.length()+location.length();fields.add(new Field(formula?"xlsbCached":"xlsbCell",text,location));
        }
    }
    private static void formulaTail(XlsbRecords.Values value) throws IOException {
        value.skip(2);long tokens=value.uint32();if(tokens>value.remaining())throw new EOFException("Truncated formula tokens");
        value.skip((int)tokens);long extra=value.uint32();if(extra>value.remaining())throw new EOFException("Truncated formula extra data");
        value.skip((int)extra);value.end();
    }
    private XlsbTextExtractor() {}
}
