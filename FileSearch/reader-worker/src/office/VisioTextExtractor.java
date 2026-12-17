import java.io.*;
import java.util.*;
import javax.xml.XMLConstants;
import javax.xml.parsers.SAXParserFactory;
import org.xml.sax.*;
import org.xml.sax.helpers.DefaultHandler;
import org.apache.poi.openxml4j.opc.*;
import org.apache.poi.openxml4j.util.ZipEntrySource;

/** VSDX stored page/shape text, without masters, field evaluation or drawing/resource rendering. */
final class VisioTextExtractor {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    static final class LimitReached extends IOException {}
    private static final String VISIO="http://schemas.microsoft.com/office/visio/2012/main";
    private static final String R="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static final String VR="http://schemas.microsoft.com/visio/2010/relationships/";
    private record Field(String text,String location) {}
    private record Page(long id,String relation) {}
    private record Shape(int depth,long id) {}
    private final List<Field> fields=new ArrayList<>();
    private int bytes,characters;
    static void read(File file,Sink sink) throws Exception {
        if(file.length()>64L*1024*1024)throw new LimitReached();
        var reader=new VisioTextExtractor();reader.readPackage(file);
        for(var field:reader.fields)sink.emit("visioShape",field.text(),field.location());
    }
    private static OPCPackage open(File file) throws Exception {
        ZipEntrySource source=GuardedZipSource.open(file.getPath());
        try {
            var names=new HashSet<String>();var entries=source.getEntries();int count=0;
            while(entries.hasMoreElements()) {
                String name=entries.nextElement().getName();
                if(++count>1000 || name==null || name.isEmpty() || !names.add(name.toLowerCase(Locale.ROOT)))
                    throw new IOException("Ambiguous Visio package entries");
            }
            return OPCPackage.open(source);
        } catch(Exception | Error failure) {try {source.close();}catch(Exception closing) {failure.addSuppressed(closing);}throw failure;}
    }
    private void readPackage(File file) throws Exception {
        try(var pkg=open(file)) {
            var roots=pkg.getRelationshipsByType(VR+"document");
            if(roots.size()!=1 || roots.getRelationship(0).getTargetMode()!=TargetMode.INTERNAL)throw new IOException("Ambiguous Visio root");
            var document=pkg.getPart(roots.getRelationship(0));
            requireType(document,"application/vnd.ms-visio.drawing.main+xml");
            parse(document,new Structure("VisioDocument"));
            var pagesRelations=document.getRelationshipsByType(VR+"pages");
            if(pagesRelations.size()!=1)throw new IOException("Ambiguous Visio pages");
            var pagesPart=related(document,pagesRelations.getRelationship(0),"application/vnd.ms-visio.pages+xml");
            var pages=new Pages();parse(pagesPart,pages);
            if(pages.pages.isEmpty())throw new IOException("No declared Visio page");
            var used=new HashSet<PackagePartName>();int number=0;
            for(var page:pages.pages) {
                var relation=pagesPart.getRelationship(page.relation());
                if(relation==null || !relation.getRelationshipType().equals(VR+"page"))throw new IOException("Missing page relationship");
                var part=related(pagesPart,relation,"application/vnd.ms-visio.page+xml");
                if(!used.add(part.getPartName()))throw new IOException("Repeated Visio page source");
                parse(part,new Shapes(++number));
            }
        }
    }
    private static PackagePart related(PackagePart parent,PackageRelationship relation,String type) throws Exception {
        if(relation==null || relation.getTargetMode()!=TargetMode.INTERNAL)throw new IOException("Missing or external Visio source");
        var part=parent.getRelatedPart(relation);requireType(part,type);return part;
    }
    private static void requireType(PackagePart part,String type) throws IOException {
        if(part==null || !type.equals(part.getContentType()))throw new IOException("Unexpected Visio content type");
    }
    private void parse(PackagePart part,DefaultHandler handler) throws Exception {
        if(part.getSize()>4*1024*1024)throw new LimitReached();
        byte[] content;try(var input=part.getInputStream()) {content=input.readNBytes(4*1024*1024+1);}
        if(content.length>4*1024*1024 || content.length>32*1024*1024-bytes)throw new LimitReached();bytes+=content.length;
        var factory=SAXParserFactory.newInstance();factory.setNamespaceAware(true);
        factory.setFeature(XMLConstants.FEATURE_SECURE_PROCESSING,true);
        factory.setFeature("http://apache.org/xml/features/disallow-doctype-decl",true);
        factory.setFeature("http://xml.org/sax/features/external-general-entities",false);
        factory.setFeature("http://xml.org/sax/features/external-parameter-entities",false);
        factory.setFeature("http://apache.org/xml/features/nonvalidating/load-external-dtd",false);
        var parser=factory.newSAXParser();parser.setProperty(XMLConstants.ACCESS_EXTERNAL_DTD,"");parser.setProperty(XMLConstants.ACCESS_EXTERNAL_SCHEMA,"");
        try(var input=new ByteArrayInputStream(content)) {parser.parse(input,handler);}
        catch(SAXException error) {if(error.getException()!=null)throw error.getException();throw error;}
    }
    private static long identity(String value) throws SAXException {
        if(value==null || !value.matches("0|[1-9][0-9]{0,9}"))throw new SAXException("Invalid Visio identity");
        long id=Long.parseLong(value);if(id>0xffffffffL)throw new SAXException("Visio identity out of range");return id;
    }
    private static class Structure extends DefaultHandler {
        final String root;int depth,nodes;
        Structure(String root) {this.root=root;}
        @Override public final void startElement(String uri,String local,String qName,Attributes a) throws SAXException {
            if(++depth>128 || ++nodes>200000)throw new SAXException(new LimitReached());
            if(a.getValue(XMLConstants.XML_NS_URI,"base")!=null)throw new SAXException("Unsupported Visio base");
            if(depth==1 && (!VISIO.equals(uri) || !root.equals(local)))throw new SAXException("Unexpected Visio root");
            start(uri,local,a);
        }
        void start(String uri,String local,Attributes a) throws SAXException {}
        @Override public void endElement(String uri,String local,String qName) throws SAXException {depth--;}
    }
    private static final class Pages extends Structure {
        final List<Page> pages=new ArrayList<>();final Set<Long> ids=new HashSet<>();final Set<String> relations=new HashSet<>();
        Long current;String relation;
        Pages() {super("Pages");}
        @Override void start(String uri,String local,Attributes a) throws SAXException {
            if(!VISIO.equals(uri))return;
            if(depth==2 && local.equals("Page")) {
                if(pages.size()>=512)throw new SAXException(new LimitReached());
                current=identity(a.getValue("ID"));relation=null;
                if(!ids.add(current))throw new SAXException("Repeated Visio page identity");
            } else if(depth==3 && current!=null && local.equals("Rel")) {
                String id=a.getValue(R,"id");
                if(relation!=null || id==null || id.isBlank() || id.length()>256 || !relations.add(id))throw new SAXException("Ambiguous page relation");
                relation=id;
            }
        }
        @Override public void endElement(String uri,String local,String qName) throws SAXException {
            if(depth==2 && current!=null) {
                if(relation==null)throw new SAXException("Missing Visio page reference");
                pages.add(new Page(current,relation));current=null;relation=null;
            }
            super.endElement(uri,local,qName);
        }
    }
    private final class Shapes extends Structure {
        final int page;final Deque<Shape> shapes=new ArrayDeque<>();final Deque<Integer> collections=new ArrayDeque<>();
        final Set<Long> ids=new HashSet<>();final Set<Long> hasText=new HashSet<>();
        final StringBuilder text=new StringBuilder();int textDepth,skip,marker,fragment;long textShape;
        Shapes(int page) {super("PageContents");this.page=page;}
        @Override void start(String uri,String local,Attributes a) throws SAXException {
            if(textDepth!=0) {
                if(marker!=0)throw new SAXException("Nested Visio text marker");
                if(skip==0) {
                    if(VISIO.equals(uri) && (local.equals("cp") || local.equals("pp") || local.equals("tp")))marker=depth;
                    else {flush();skip=depth;}
                }
                return;
            }
            if(!VISIO.equals(uri))return;
            if(local.equals("Shapes") && (depth==2 || !shapes.isEmpty() && depth==shapes.peek().depth()+1))collections.push(depth);
            else if(local.equals("Shape") && !collections.isEmpty() && depth==collections.peek()+1) {
                long id=identity(a.getValue("ID"));
                if(ids.size()>=10000)throw new SAXException(new LimitReached());
                if(!ids.add(id))throw new SAXException("Repeated shape identity");shapes.push(new Shape(depth,id));
            } else if(local.equals("Text") && !shapes.isEmpty() && depth==shapes.peek().depth()+1) {
                textShape=shapes.peek().id();if(!hasText.add(textShape))throw new SAXException("Repeated shape text");
                textDepth=depth;fragment=0;
            }
        }
        @Override public void characters(char[] value,int offset,int count) throws SAXException {
            if(marker!=0 && count!=0)throw new SAXException("Nonempty Visio text marker");
            if(textDepth==0 || skip!=0)return;
            if(count>65536-text.length())throw new SAXException(new LimitReached());text.append(value,offset,count);
        }
        private void flush() throws SAXException {
            if(text.length()==0)return;String value=text.toString();text.setLength(0);
            if(value.isBlank())return;
            if(value.indexOf(0xfffd)>=0)throw new SAXException("Unconfirmed Visio string");
            String location="VSDX / 页面 "+page+" / 图形 "+textShape+" / 文本段 "+(++fragment);
            if(fields.size()>=10000 || value.length()+location.length()>1000000-characters)throw new SAXException(new LimitReached());
            characters+=value.length()+location.length();fields.add(new Field(value,location));
        }
        @Override public void endElement(String uri,String local,String qName) throws SAXException {
            if(depth==marker)marker=0;
            if(depth==skip)skip=0;
            if(depth==textDepth) {flush();textDepth=0;}
            if(!shapes.isEmpty() && depth==shapes.peek().depth())shapes.pop();
            if(!collections.isEmpty() && depth==collections.peek())collections.pop();
            super.endElement(uri,local,qName);
        }
    }
    private VisioTextExtractor() {}
}
