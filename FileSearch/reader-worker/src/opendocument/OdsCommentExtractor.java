import java.io.*;
import java.util.*;
import javax.xml.XMLConstants;
import javax.xml.parsers.SAXParserFactory;
import org.xml.sax.*;
import org.xml.sax.helpers.DefaultHandler;

/** ODS annotations retain their real logical cell positions, including repeated empty cells. */
final class OdsCommentExtractor {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    static final class LimitReached extends IOException {}
    private static final String OFFICE="urn:oasis:names:tc:opendocument:xmlns:office:1.0";
    private static final String TEXT="urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private static final String TABLE="urn:oasis:names:tc:opendocument:xmlns:table:1.0";
    private static final String DC="http://purl.org/dc/elements/1.1/";
    private record Fragment(int paragraph,String text) {}
    private record Comment(int sheet,String sheetName,long row,long column,long rows,long columns,
        String id,List<Fragment> fragments) {}
    private record Located(Comment comment,long row,long column) {}

    static boolean read(File input,int maximum,Sink sink) throws Exception {
        try(var zip=GuardedZipSource.open(input.getPath())) {
            var entry=zip.getEntry("content.xml");
            if(entry==null || entry.isDirectory())throw new IOException("MissingContent");
            var factory=SAXParserFactory.newInstance();factory.setNamespaceAware(true);
            factory.setFeature("http://apache.org/xml/features/disallow-doctype-decl",true);
            factory.setFeature("http://xml.org/sax/features/external-general-entities",false);
            factory.setFeature("http://xml.org/sax/features/external-parameter-entities",false);
            factory.setFeature("http://apache.org/xml/features/nonvalidating/load-external-dtd",false);
            var parser=factory.newSAXParser();
            parser.setProperty(XMLConstants.ACCESS_EXTERNAL_DTD,"");
            parser.setProperty(XMLConstants.ACCESS_EXTERNAL_SCHEMA,"");
            var handler=new Comments(maximum);
            try(var stream=zip.getInputStream(entry)) {parser.parse(stream,handler);}
            catch(Stopped limit) {throw new LimitReached();}
            var ids=new HashMap<String,Integer>();var cells=new HashMap<String,Integer>();
            for(var comment:handler.comments) {
                if(comment.id()!=null)ids.merge(comment.id(),1,Integer::sum);
                cells.merge(cellKey(comment),1,Integer::sum);
            }
            var located=new ArrayList<Located>();
            for(var comment:handler.comments) {
                if(handler.sheetNames.get(comment.sheetName())!=1 || cells.get(cellKey(comment))!=1 ||
                    comment.id()!=null && ids.get(comment.id())!=1) {handler.complete=false;continue;}
                if(comment.fragments().isEmpty())continue;
                long available=10000-located.size();
                if(comment.rows()>available || comment.columns()>available/comment.rows())throw new LimitReached();
                for(long r=0;r<comment.rows();r++)for(long c=0;c<comment.columns();c++)
                    located.add(new Located(comment,Math.addExact(comment.row(),r),Math.addExact(comment.column(),c)));
            }
            located.sort(Comparator.comparingInt((Located value)->value.comment().sheet()).thenComparingLong(Located::row).thenComparingLong(Located::column));
            for(var value:located) {
                var comment=value.comment();
                for(var fragment:comment.fragments())
                    sink.emit("commentText",fragment.text(),comment.sheetName()+" ! "+columnName(value.column())+value.row()+"，批注，第 "+fragment.paragraph()+" 段");
            }
            return handler.complete;
        }
    }
    private static String cellKey(Comment value) {return value.sheet()+":"+value.row()+":"+value.column();}
    private static String columnName(long value) {
        var text=new StringBuilder();while(value>0) {value--;text.append((char)('A'+value%26));value/=26;}
        return text.reverse().toString();
    }
    private static final class Stopped extends SAXException {}
    private static final class Comments extends DefaultHandler {
        final List<Comment> comments=new ArrayList<>();
        final Map<String,Integer> sheetNames=new HashMap<>();
        private final int maximum;
        private final StringBuilder text=new StringBuilder();
        private int depth,nodes,body,spreadsheet,sheetDepth,rowDepth,cellDepth,annotation,paragraph,skipped;
        private int sheet,paragraphNumber,totalParagraphs,totalFragments,total;
        private long row,column,rows,columns;
        private String sheetName;
        private boolean covered;
        private Comment current;
        boolean complete=true;
        Comments(int maximum) {this.maximum=maximum;}
        @Override public void startElement(String uri,String local,String name,Attributes attributes) throws SAXException {
            if(++depth>256 || ++nodes>1_000_000)throw new Stopped();
            if(skipped!=0)return;
            if(annotation!=0) {annotationStart(uri,local,attributes);return;}
            if(OFFICE.equals(uri) && "body".equals(local) && body==0) {body=depth;return;}
            if(body!=0 && depth==body+1 && OFFICE.equals(uri) && "spreadsheet".equals(local)) {spreadsheet=depth;return;}
            if(spreadsheet==0)return;
            if(TABLE.equals(uri) && "table".equals(local)) {
                if(depth!=spreadsheet+1) {complete=false;skipped=depth;return;}
                if(++sheet>10000)throw new Stopped();
                sheetName=attributes.getValue(TABLE,"name");
                if(sheetName==null || sheetName.isEmpty() || sheetName.length()>1024)throw new SAXException("Invalid sheet name");
                sheetNames.merge(sheetName,1,Integer::sum);sheetDepth=depth;row=1;return;
            }
            if(sheetDepth==0)return;
            if(TABLE.equals(uri) && "table-row".equals(local) && rowDepth==0) {
                rowDepth=depth;rows=repeat(attributes,"number-rows-repeated");column=1;return;
            }
            if(rowDepth==0) {
                if(TABLE.equals(uri) && Set.of("table-row-group","table-header-rows","table-rows").contains(local))return;
                if(!TABLE.equals(uri) || !Set.of("table-column","table-column-group","table-header-columns","table-columns").contains(local))complete=false;
                skipped=depth;return;
            }
            if(TABLE.equals(uri) && ("table-cell".equals(local) || "covered-table-cell".equals(local)) && depth==rowDepth+1) {
                cellDepth=depth;columns=repeat(attributes,"number-columns-repeated");covered="covered-table-cell".equals(local);return;
            }
            if(cellDepth==0)return;
            if(OFFICE.equals(uri) && "annotation".equals(local)) {
                if(depth!=cellDepth+1 || covered) {complete=false;skipped=depth;return;}
                if(comments.size()>=10000)throw new Stopped();
                var id=attributes.getValue(OFFICE,"name");
                if(id!=null && (id.isBlank() || id.length()>1024)) {complete=false;skipped=depth;return;}
                current=new Comment(sheet,sheetName,row,column,rows,columns,id,new ArrayList<>());
                comments.add(current);annotation=depth;paragraphNumber=0;return;
            }
            // Other cell subtrees cannot smuggle an annotation or nested table into this cell.
            if(depth==cellDepth+1)skipped=depth;
        }
        private void annotationStart(String uri,String local,Attributes attributes) throws SAXException {
            if(depth==annotation+1 && DC.equals(uri) && ("creator".equals(local) || "date".equals(local))) {skipped=depth;return;}
            if(TEXT.equals(uri)) {
                if(("p".equals(local) || "h".equals(local)) && paragraph==0) {
                    if(++totalParagraphs>10000)throw new Stopped();
                    paragraph=depth;paragraphNumber++;return;
                }
                if(paragraph==0 && Set.of("list","list-item","list-header").contains(local))return;
                if(paragraph!=0) {
                    if("span".equals(local) || "a".equals(local))return;
                    if("tab".equals(local)) {append("\t");return;}
                    if("line-break".equals(local)) {append("\n");return;}
                    if("s".equals(local)) {
                        int count;
                        try {var raw=attributes.getValue(TEXT,"c");count=raw==null?1:Integer.parseInt(raw);}
                        catch(NumberFormatException invalid) {complete=false;flush();skipped=depth;return;}
                        if(count<1) {complete=false;flush();skipped=depth;return;}
                        if(count>maximum-total)throw new Stopped();
                        append(" ".repeat(count));return;
                    }
                }
            }
            flush();complete=false;skipped=depth;
        }
        @Override public void characters(char[] value,int start,int length) throws SAXException {
            if(annotation!=0 && paragraph!=0 && skipped==0)append(new String(value,start,length));
        }
        @Override public void endElement(String uri,String local,String name) throws SAXException {
            if(skipped==depth)skipped=0;
            if(paragraph==depth) {flush();paragraph=0;}
            if(annotation==depth) {annotation=0;current=null;}
            if(cellDepth==depth) {column=add(column,columns);cellDepth=0;}
            if(rowDepth==depth) {row=add(row,rows);rowDepth=0;}
            if(sheetDepth==depth)sheetDepth=0;
            if(spreadsheet==depth)spreadsheet=0;
            if(body==depth)body=0;
            depth--;
        }
        private void append(String value) throws SAXException {
            if(value.length()>maximum-total)throw new Stopped();
            text.append(value);total+=value.length();
        }
        private void flush() throws SAXException {
            if(text.isEmpty())return;
            if(++totalFragments>10000)throw new Stopped();
            current.fragments().add(new Fragment(paragraphNumber,text.toString()));text.setLength(0);
        }
        private static long repeat(Attributes attributes,String name) throws SAXException {
            var raw=attributes.getValue(TABLE,name);
            if(raw==null)return 1;
            try {long value=Long.parseLong(raw);if(value>0)return value;}
            catch(NumberFormatException invalid) {}
            throw new SAXException("Invalid repetition count");
        }
        private static long add(long left,long right) throws SAXException {
            try {return Math.addExact(left,right);}
            catch(ArithmeticException invalid) {throw new SAXException("Spreadsheet position overflow",invalid);}
        }
    }
    private OdsCommentExtractor() {}
}

