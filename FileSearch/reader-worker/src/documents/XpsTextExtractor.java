import java.io.*;
import java.net.URI;
import java.util.*;
import javax.xml.XMLConstants;
import javax.xml.parsers.SAXParserFactory;
import org.xml.sax.*;
import org.xml.sax.helpers.DefaultHandler;
import org.apache.poi.openxml4j.util.ZipEntrySource;

/** Local XPS 2005 package graph and stored Unicode glyph strings; no rendering or font/resource loading. */
final class XpsTextExtractor {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    static final class LimitReached extends IOException {}
    private static final String XPS="http://schemas.microsoft.com/xps/2005/06";
    private static final String REL="http://schemas.openxmlformats.org/package/2006/relationships";
    private static final String TYPES="http://schemas.openxmlformats.org/package/2006/content-types";
    private static final String MIME="application/vnd.ms-package.xps-";
    private record Field(String text,String location) {}
    private final List<Field> fields=new ArrayList<>();
    private long xmlBytes;
    private int characters,pages;
    static void read(File input,Sink sink) throws Exception {
        if(input.length()>64L*1024*1024)throw new LimitReached();
        var reader=new XpsTextExtractor();reader.packageText(input);
        for(var field:reader.fields)sink.emit("xpsGlyphs",field.text(),field.location());
    }
    private void packageText(File input) throws Exception {
        try(var zip=GuardedZipSource.open(input.getPath())) {
            validateEntries(zip);
            var types=new Types();parse(zip,"[Content_Types].xml",types);
            var relationships=new Relationships();parse(zip,"_rels/.rels",relationships);
            if(relationships.target==null)throw new IOException("Missing fixed representation");
            String sequence=resolve("",relationships.target);types.require(sequence,MIME+"fixeddocumentsequence+xml");
            var documents=new References("FixedDocumentSequence","DocumentReference");parse(zip,sequence,documents);
            if(documents.sources.isEmpty())throw new IOException("Missing fixed document");
            var seenDocuments=new HashSet<String>();var seenPages=new HashSet<String>();
            for(var source:documents.sources) {
                String document=resolve(sequence,source);
                if(!seenDocuments.add(document))throw new IOException("Duplicate fixed document");
                types.require(document,MIME+"fixeddocument+xml");
                var references=new References("FixedDocument","PageContent");parse(zip,document,references);
                if(references.sources.isEmpty())throw new IOException("Missing fixed page");
                for(var pageSource:references.sources) {
                    if(++pages>512)throw new LimitReached();
                    String page=resolve(document,pageSource);
                    if(!seenPages.add(page))throw new IOException("Duplicate fixed page");
                    types.require(page,MIME+"fixedpage+xml");parse(zip,page,new Glyphs(pages));
                }
            }
        }
    }
    // Check both random-access and streaming fallback inventories before trusting part names.
    private static void validateEntries(ZipEntrySource zip) throws IOException {
        var seen=new HashSet<String>();var entries=zip.getEntries();int count=0;
        while(entries.hasMoreElements()) {
            var entry=entries.nextElement();String name=entry.getName();
            if(++count>1000 || name==null || name.isEmpty() || !seen.add(name.toLowerCase(Locale.ROOT)))
                throw new IOException("Ambiguous XPS package entries");
            // OPC's required content-types item is a reserved ZIP name, not a
            // normal part URI; Java URI correctly rejects its literal brackets.
            if(!entry.isDirectory() && !name.equals("[Content_Types].xml") && !name.equals(resolve("",name)))
                throw new IOException("Noncanonical XPS part name");
        }
    }
    private void parse(ZipEntrySource zip,String path,DefaultHandler handler) throws Exception {
        var entry=zip.getEntry(path);
        if(entry==null || entry.isDirectory() || !path.equals(entry.getName()))throw new IOException("Missing XPS part");
        if(entry.getSize()>4*1024*1024)throw new LimitReached();
        byte[] bytes;
        try(var input=zip.getInputStream(entry)) {bytes=input.readNBytes(4*1024*1024+1);}
        if(bytes.length>4*1024*1024 || bytes.length>32L*1024*1024-xmlBytes)throw new LimitReached();
        xmlBytes+=bytes.length;
        var factory=SAXParserFactory.newInstance();factory.setNamespaceAware(true);
        factory.setFeature(XMLConstants.FEATURE_SECURE_PROCESSING,true);
        factory.setFeature("http://apache.org/xml/features/disallow-doctype-decl",true);
        factory.setFeature("http://xml.org/sax/features/external-general-entities",false);
        factory.setFeature("http://xml.org/sax/features/external-parameter-entities",false);
        factory.setFeature("http://apache.org/xml/features/nonvalidating/load-external-dtd",false);
        var parser=factory.newSAXParser();parser.setProperty(XMLConstants.ACCESS_EXTERNAL_DTD,"");
        parser.setProperty(XMLConstants.ACCESS_EXTERNAL_SCHEMA,"");
        try(var input=new ByteArrayInputStream(bytes)) {parser.parse(input,handler);}
        catch(SAXException error) {if(error.getException() instanceof LimitReached limit)throw limit;throw error;}
    }
    static String resolve(String parent,String target) throws IOException {
        if(target==null || target.isEmpty() || target.length()>4096 || target.indexOf('\\')>=0 || target.indexOf('%')>=0)
            throw new IOException("Unsupported XPS part path");
        try {
            var uri=new URI(target);
            if(uri.isAbsolute() || uri.getRawAuthority()!=null || uri.getRawQuery()!=null || uri.getRawFragment()!=null)
                throw new IOException("Nonlocal XPS part");
            String path=uri.getRawPath();
            if(path==null || path.endsWith("/"))throw new IOException("Invalid XPS part path");
            var parts=new ArrayDeque<String>();
            if(!path.startsWith("/")) {
                int slash=parent.lastIndexOf('/');
                if(slash>=0)for(String part:parent.substring(0,slash).split("/"))parts.addLast(part);
            }
            for(String part:path.split("/")) {
                if(part.isEmpty() || part.equals("."))continue;
                if(part.equals("..")) {if(parts.isEmpty())throw new IOException("XPS path escapes package");parts.removeLast();}
                else parts.addLast(part);
            }
            if(parts.isEmpty())throw new IOException("Missing XPS part name");
            return String.join("/",parts);
        } catch(java.net.URISyntaxException invalid) {throw new IOException("Invalid XPS URI",invalid);}
    }
    private abstract static class Structured extends DefaultHandler {
        final String namespace,root;int depth;
        Structured(String namespace,String root) {this.namespace=namespace;this.root=root;}
        @Override public final void startElement(String uri,String local,String qName,Attributes attributes) throws SAXException {
            if(++depth>128 || attributes.getValue(XMLConstants.XML_NS_URI,"base")!=null)throw new SAXException("Unsupported XML structure");
            if(depth==1 && (!namespace.equals(uri) || !root.equals(local)))throw new SAXException("Unexpected XPS root");
            start(uri,local,attributes);
        }
        void start(String uri,String local,Attributes attributes) throws SAXException {}
        @Override public void endElement(String uri,String local,String qName) throws SAXException {depth--;}
    }
    private static final class Types extends Structured {
        final Map<String,String> overrides=new HashMap<>(),defaults=new HashMap<>();
        Types() {super(TYPES,"Types");}
        @Override void start(String uri,String local,Attributes a) throws SAXException {
            if(depth!=2 || !TYPES.equals(uri))return;
            String type=a.getValue("ContentType");if(type==null || overrides.size()+defaults.size()>=1000)throw new SAXException("Invalid content types");
            try {
                if(local.equals("Override")) {
                    String key=resolve("",a.getValue("PartName"));
                    if(overrides.putIfAbsent(key,type)!=null)throw new IOException("Duplicate type override");
                } else if(local.equals("Default")) {
                    String key=a.getValue("Extension");
                    if(key==null || key.isEmpty() || defaults.putIfAbsent(key.toLowerCase(Locale.ROOT),type)!=null)
                        throw new IOException("Invalid default type");
                }
            } catch(IOException invalid) {throw new SAXException(invalid);}
        }
        void require(String path,String expected) throws IOException {
            String value=overrides.get(path);
            if(value==null) {int dot=path.lastIndexOf('.');value=dot<0?null:defaults.get(path.substring(dot+1).toLowerCase(Locale.ROOT));}
            if(!expected.equals(value))throw new IOException("Unexpected XPS content type");
        }
    }
    private static final class Relationships extends Structured {
        final Set<String> ids=new HashSet<>();String target;
        Relationships() {super(REL,"Relationships");}
        @Override void start(String uri,String local,Attributes a) throws SAXException {
            if(depth!=2 || !REL.equals(uri) || !local.equals("Relationship"))return;
            String id=a.getValue("Id");
            if(id==null || id.isEmpty() || ids.size()>=1000 || !ids.add(id))throw new SAXException("Invalid relationship identity");
            if(!(XPS+"/fixedrepresentation").equals(a.getValue("Type")))return;
            if(target!=null || a.getValue("TargetMode")!=null && !a.getValue("TargetMode").equals("Internal"))
                throw new SAXException("Ambiguous or external fixed representation");
            target=a.getValue("Target");if(target==null)throw new SAXException("Missing representation target");
        }
    }
    private static final class References extends Structured {
        final String child;final List<String> sources=new ArrayList<>();
        References(String root,String child) {super(XPS,root);this.child=child;}
        @Override void start(String uri,String local,Attributes a) throws SAXException {
            if(depth!=2 || !XPS.equals(uri) || !child.equals(local))return;
            String source=a.getValue("Source");
            if(source==null || source.isEmpty() || sources.size()>=512)throw new SAXException("Invalid XPS part reference");
            sources.add(source);
        }
    }
    private final class Glyphs extends Structured {
        final int page;int ordinal,skip;
        Glyphs(int page) {super(XPS,"FixedPage");this.page=page;}
        @Override void start(String uri,String local,Attributes a) throws SAXException {
            if(depth==1 || skip!=0)return;
            if(!XPS.equals(uri) || !(local.equals("Canvas") || local.equals("Glyphs"))) {skip=depth;return;}
            if(local.equals("Canvas"))return;
            skip=depth;if(++ordinal>10000)throw new SAXException(new LimitReached());
            String text=a.getValue("UnicodeString");
            if(text==null || text.isBlank())return;
            if(text.indexOf('\ufffd')>=0)throw new SAXException("Unconfirmed glyph string");
            String location="XPS / 第 "+page+" 页 / 字形片段 "+ordinal;
            if(text.length()>65536 || fields.size()>=10000 || text.length()+location.length()>1000000-characters)
                throw new SAXException(new LimitReached());
            characters+=text.length()+location.length();fields.add(new Field(text,location));
        }
        @Override public void endElement(String uri,String local,String qName) throws SAXException {
            if(skip==depth)skip=0;super.endElement(uri,local,qName);
        }
    }
    private XpsTextExtractor() {}
}
