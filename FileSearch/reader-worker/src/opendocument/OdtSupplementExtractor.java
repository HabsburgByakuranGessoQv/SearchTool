import java.io.*;
import java.util.*;
import javax.xml.XMLConstants;
import javax.xml.parsers.SAXParserFactory;
import org.xml.sax.*;
import org.xml.sax.helpers.DefaultHandler;

/** Inline ODT notes and annotations are independent stories, not continuations of body text. */
final class OdtSupplementExtractor {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    static final class LimitReached extends IOException {}
    private static final String OFFICE="urn:oasis:names:tc:opendocument:xmlns:office:1.0";
    private static final String TEXT="urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private static final String DRAW="urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
    private static final String DC="http://purl.org/dc/elements/1.1/";
    private static final String TABLE="urn:oasis:names:tc:opendocument:xmlns:table:1.0";
    private record Fragment(int paragraph,String text,String tableLocation) {}
    private static final class TableState {
        final int depth,number;int row,column,rowDepth,cellDepth;
        TableState(int depth,int number){this.depth=depth;this.number=number;}
    }
    private static final class Story {
        final String key,label,kind;
        final List<Fragment> fragments=new ArrayList<>();
        boolean valid=true;
        Story(String key,String label,String kind) {this.key=key;this.label=label;this.kind=kind;}
    }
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
            var handler=new Stories(maximum);
            try(var stream=zip.getInputStream(entry)) {parser.parse(stream,handler);}
            catch(Stopped limit) {throw new LimitReached();}
            var duplicates=new HashSet<String>(); var seen=new HashSet<String>();
            for(var story:handler.stories)
                if(story.key!=null && !seen.add(story.key))duplicates.add(story.key);
            for(var story:handler.stories) {
                if(!story.valid || duplicates.contains(story.key)) {handler.complete=false;continue;}
                for(var fragment:story.fragments)
                    sink.emit(story.kind,fragment.text(),story.label+fragment.tableLocation()+"，第 "+fragment.paragraph()+" 段");
            }
            return handler.complete;
        }
    }
    private static final class Stopped extends SAXException {}
    private static final class Stories extends DefaultHandler {
        final List<Story> stories=new ArrayList<>();
        private final int maximum;
        private final StringBuilder text=new StringBuilder();
        private int depth,nodes,body,main,bodyParagraph,storyDepth,storyBody,paragraph,skipped;
        private int noteNumber,commentNumber,paragraphNumber,totalParagraphs,totalFragments,total;
        private Story current;
        private final Deque<TableState> tables=new ArrayDeque<>();
        private int tableNumber,totalTables;
        private String paragraphTableLocation="";
        private boolean noteBodySeen;
        boolean complete=true;
        Stories(int maximum) {this.maximum=maximum;}
        @Override public void startElement(String uri,String local,String name,Attributes attributes) throws SAXException {
            if(++depth>256 || ++nodes>1_000_000)throw new Stopped();
            if(skipped!=0)return;
            if(OFFICE.equals(uri) && "body".equals(local) && body==0) {body=depth;return;}
            if(body!=0 && depth==body+1 && OFFICE.equals(uri) && "text".equals(local)) {main=depth;return;}
            if(main==0)return;
            if(current==null) {
                if(DRAW.equals(uri) || TEXT.equals(uri) && Set.of("tracked-changes","changed-region","deletion","hidden-text","hidden-paragraph").contains(local))
                    {skipped=depth;return;}
                if(TEXT.equals(uri) && ("p".equals(local) || "h".equals(local)) && bodyParagraph==0) {bodyParagraph=depth;return;}
                boolean note=TEXT.equals(uri) && "note".equals(local);
                boolean comment=OFFICE.equals(uri) && "annotation".equals(local);
                if(!note && !comment)return;
                if(bodyParagraph==0) {complete=false;skipped=depth;return;}
                if(stories.size()>=10000)throw new Stopped();
                String key,label,kind;
                if(note) {
                    var type=attributes.getValue(TEXT,"note-class");
                    if(!"footnote".equals(type) && !"endnote".equals(type)) {complete=false;skipped=depth;return;}
                    var id=attributes.getValue(TEXT,"id");
                    if(id==null || id.isBlank() || id.length()>1024) {complete=false;skipped=depth;return;}
                    key="note:"+id;label=("endnote".equals(type)?"尾注 ":"脚注 ")+(++noteNumber);kind="noteText";
                } else {
                    var id=attributes.getValue(OFFICE,"name");
                    if(id!=null && (id.isBlank() || id.length()>1024)) {complete=false;skipped=depth;return;}
                    key=id==null?null:"comment:"+id;label="传统批注 "+(++commentNumber);kind="commentText";
                }
                current=new Story(key,label,kind);stories.add(current);storyDepth=depth;
                storyBody=comment?depth:0;noteBodySeen=comment;paragraphNumber=0;tableNumber=0;tables.clear();return;
            }
            if(storyBody==0 && depth==storyDepth+1 && TEXT.equals(uri) && "note-citation".equals(local))
                {skipped=depth;return;}
            if(storyBody==0 && depth==storyDepth+1 && TEXT.equals(uri) && "note-body".equals(local)) {
                if(noteBodySeen) {current.valid=false;complete=false;skipped=depth;return;}
                noteBodySeen=true;storyBody=depth;return;
            }
            if(depth==storyDepth+1 && DC.equals(uri) && ("creator".equals(local) || "date".equals(local)))
                {skipped=depth;return;}
            if(storyBody!=0 && TABLE.equals(uri) && paragraph==0) {
                if("table".equals(local) && (tables.isEmpty() || tables.peekLast().cellDepth!=0)) {
                    if(tables.size()>=16 || ++totalTables>10000)throw new Stopped();
                    tables.addLast(new TableState(depth,++tableNumber));return;
                }
                if(!tables.isEmpty()) {
                    var table=tables.peekLast();
                    if("table-row".equals(local) && table.rowDepth==0) {
                        if(++table.row>100000)throw new Stopped();
                        table.column=0;table.rowDepth=depth;
                        if(!single(attributes.getValue(TABLE,"number-rows-repeated"))) {
                            current.valid=false;complete=false;skipped=depth;
                        }
                        return;
                    }
                    if(("table-cell".equals(local) || "covered-table-cell".equals(local)) && table.rowDepth!=0 && table.cellDepth==0) {
                        if(++table.column>100000)throw new Stopped();
                        table.cellDepth=depth;
                        if(!single(attributes.getValue(TABLE,"number-columns-repeated"))) {
                            current.valid=false;complete=false;skipped=depth;
                        } else if("covered-table-cell".equals(local)) {complete=false;skipped=depth;}
                        return;
                    }
                    if(table.rowDepth==0 && Set.of("table-header-rows","table-rows","table-row-group").contains(local))return;
                    if(table.rowDepth==0 && Set.of("table-column","table-columns","table-header-columns","table-column-group").contains(local))
                        {skipped=depth;return;}
                }
                flush();complete=false;skipped=depth;return;
            }
            if(storyBody!=0 && TEXT.equals(uri)) {
                if(("p".equals(local) || "h".equals(local)) && paragraph==0) {
                    if(!tables.isEmpty() && tables.peekLast().cellDepth==0) {complete=false;skipped=depth;return;}
                    if(++totalParagraphs>10000)throw new Stopped();
                    paragraph=depth;paragraphNumber++;
                    var location=new StringBuilder();
                    for(var table:tables)location.append("，表 ").append(table.number).append("，第 ").append(table.row).append(" 行，第 ").append(table.column).append(" 列");
                    paragraphTableLocation=location.toString();return;
                }
                if(paragraph==0 && Set.of("list","list-item","list-header").contains(local))return;
                if(paragraph!=0) {
                    if("span".equals(local) || "a".equals(local))return;
                    if("tab".equals(local)) {append("\t");return;}
                    if("line-break".equals(local)) {append("\n");return;}
                    if("s".equals(local)) {
                        var raw=attributes.getValue(TEXT,"c");int count;
                        try {count=raw==null?1:Integer.parseInt(raw);}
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
            if(current!=null && paragraph!=0 && skipped==0)append(new String(value,start,length));
        }
        @Override public void endElement(String uri,String local,String name) throws SAXException {
            if(skipped==depth)skipped=0;
            if(paragraph==depth) {flush();paragraph=0;}
            if(!tables.isEmpty()) {
                var table=tables.peekLast();
                if(table.cellDepth==depth)table.cellDepth=0;
                if(table.rowDepth==depth)table.rowDepth=0;
                if(table.depth==depth)tables.removeLast();
            }
            if(storyBody==depth)storyBody=0;
            if(storyDepth==depth) {
                if(!noteBodySeen)complete=false;
                current=null;storyDepth=0;tables.clear();
            }
            if(bodyParagraph==depth)bodyParagraph=0;
            if(main==depth)main=0;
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
            current.fragments.add(new Fragment(paragraphNumber,text.toString(),paragraphTableLocation));text.setLength(0);
        }
        private static boolean single(String raw) {
            if(raw==null)return true;
            try{return raw.length()<=10 && Integer.parseInt(raw)==1;}catch(NumberFormatException invalid){return false;}
        }
    }
    private OdtSupplementExtractor() {}
}

