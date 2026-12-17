import java.io.*;
import java.util.*;
import javax.xml.XMLConstants;
import javax.xml.parsers.SAXParserFactory;
import org.xml.sax.*;
import org.xml.sax.helpers.DefaultHandler;

/** Reads only note-class text boxes directly owned by a slide's presentation:notes. */
final class OdpNotesExtractor {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    static final class LimitReached extends IOException {}
    private static final String OFFICE="urn:oasis:names:tc:opendocument:xmlns:office:1.0";
    private static final String TEXT="urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private static final String DRAW="urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
    private static final String PRESENTATION="urn:oasis:names:tc:opendocument:xmlns:presentation:1.0";

    static boolean read(File input,int maximum,Sink sink) throws Exception {
        try(var zip=GuardedZipSource.open(input.getPath())) {
            var entry=zip.getEntry("content.xml");
            if(entry==null || entry.isDirectory())throw new IOException("MissingContent");
            var factory=SAXParserFactory.newInstance();
            factory.setNamespaceAware(true);
            factory.setFeature("http://apache.org/xml/features/disallow-doctype-decl",true);
            factory.setFeature("http://xml.org/sax/features/external-general-entities",false);
            factory.setFeature("http://xml.org/sax/features/external-parameter-entities",false);
            factory.setFeature("http://apache.org/xml/features/nonvalidating/load-external-dtd",false);
            var parser=factory.newSAXParser();
            parser.setProperty(XMLConstants.ACCESS_EXTERNAL_DTD,"");
            parser.setProperty(XMLConstants.ACCESS_EXTERNAL_SCHEMA,"");
            var notes=new Notes(maximum,sink);
            try(var stream=zip.getInputStream(entry)) {parser.parse(stream,notes);}
            catch(Stopped limit) {throw new LimitReached();}
            catch(SAXException error) {if(error.getException()!=null)throw error.getException();throw error;}
            return notes.complete;
        }
    }
    private static final class Stopped extends SAXException {}
    private record ListContainer(int depth,String kind) {}
    private static final class Notes extends DefaultHandler {
        private final int maximum;
        private final Sink sink;
        private final StringBuilder text=new StringBuilder();
        private int depth,nodes,body,presentation,page,notes,frame,box,paragraph,skipped;
        private int slide,paragraphNumber,totalParagraphs,total;
        private final Deque<ListContainer> lists=new ArrayDeque<>();
        private int listNodes;
        boolean complete=true;
        Notes(int maximum,Sink sink) {this.maximum=maximum;this.sink=sink;}
        @Override public void startElement(String uri,String local,String name,Attributes attributes) throws SAXException {
            if(++depth>256 || ++nodes>1_000_000)throw new Stopped();
            if(skipped!=0)return;
            if(OFFICE.equals(uri) && "body".equals(local) && body==0) {body=depth;return;}
            if(body!=0 && depth==body+1 && OFFICE.equals(uri) && "presentation".equals(local))
                {presentation=depth;return;}
            if(presentation==0)return;
            if(depth==presentation+1 && DRAW.equals(uri) && "page".equals(local)) {
                if(++slide>10000)throw new Stopped();
                page=depth;paragraphNumber=0;return;
            }
            if(page==0)return;
            if(PRESENTATION.equals(uri) && "notes".equals(local)) {
                if(depth==page+1)notes=depth;
                else {complete=false;skipped=depth;}
                return;
            }
            if(notes==0)return;
            if(depth==notes+1 && DRAW.equals(uri) && "frame".equals(local)) {
                var kind=attributes.getValue(PRESENTATION,"class");
                if("notes".equals(kind)) {frame=depth;return;}
                if(!java.util.Set.of("header","footer","date-time","page-number").contains(kind==null?"":kind))complete=false;
                skipped=depth;return;
            }
            if(depth==notes+1 && DRAW.equals(uri) && "page-thumbnail".equals(local)) {skipped=depth;return;}
            if(frame!=0 && depth==frame+1 && DRAW.equals(uri) && "text-box".equals(local)) {box=depth;lists.clear();return;}
            if(box!=0 && paragraph==0 && TEXT.equals(uri) && Set.of("list","list-item","list-header").contains(local)) {
                var parent=lists.peekLast();
                boolean direct=parent==null ? depth==box+1 : depth==parent.depth()+1;
                boolean valid=direct && ("list".equals(local)
                    ? parent==null || "list-item".equals(parent.kind()) || "list-header".equals(parent.kind())
                    : parent!=null && "list".equals(parent.kind()));
                if(!valid) {complete=false;skipped=depth;return;}
                if(lists.size()>=32 || ++listNodes>100000)throw new Stopped();
                lists.addLast(new ListContainer(depth,local));return;
            }
            var listParent=lists.peekLast();
            boolean paragraphParent=box!=0 && (listParent==null ? depth==box+1 : depth==listParent.depth()+1 &&
                ("list-item".equals(listParent.kind()) || "list-header".equals(listParent.kind())));
            if(paragraphParent && TEXT.equals(uri) && ("p".equals(local) || "h".equals(local))) {
                if(++totalParagraphs>10000)throw new Stopped();
                paragraph=depth;paragraphNumber++;return;
            }
            if(paragraph!=0 && TEXT.equals(uri)) {
                if("span".equals(local) || "a".equals(local))return;
                if("tab".equals(local)) {append("\t");return;}
                if("line-break".equals(local)) {append("\n");return;}
                if("s".equals(local)) {
                    var raw=attributes.getValue(TEXT,"c");
                    int count;
                    try {count=raw==null?1:Integer.parseInt(raw);}
                    catch(NumberFormatException invalid) {complete=false;flush();skipped=depth;return;}
                    if(count<1) {complete=false;flush();skipped=depth;return;}
                    if(count>maximum-total-text.length())throw new Stopped();
                    append(" ".repeat(count));return;
                }
            }
            // Unknown structures cannot concatenate text from either side or expose field values.
            if(paragraph!=0)flush();
            complete=false;skipped=depth;
        }
        @Override public void characters(char[] value,int start,int length) throws SAXException {
            if(paragraph!=0 && skipped==0)append(new String(value,start,length));
        }
        @Override public void endElement(String uri,String local,String name) throws SAXException {
            if(skipped==depth)skipped=0;
            if(paragraph==depth) {flush();paragraph=0;}
            if(!lists.isEmpty() && lists.peekLast().depth()==depth)lists.removeLast();
            if(box==depth){box=0;lists.clear();}
            if(frame==depth)frame=0;
            if(notes==depth)notes=0;
            if(page==depth)page=0;
            if(presentation==depth)presentation=0;
            if(body==depth)body=0;
            depth--;
        }
        private void append(String value) throws SAXException {
            if(value.length()>maximum-total-text.length())throw new Stopped();
            text.append(value);
        }
        private void flush() throws SAXException {
            if(text.isEmpty())return;
            try {sink.emit("notesText",text.toString(),"第 "+slide+" 张幻灯片，备注，第 "+paragraphNumber+" 段");}
            catch(Exception error) {throw new SAXException(error);}
            total+=text.length();text.setLength(0);
        }
    }
    private OdpNotesExtractor() {}
}

