import java.io.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import javax.xml.XMLConstants;
import javax.xml.parsers.SAXParserFactory;
import org.xml.sax.*;
import org.xml.sax.helpers.DefaultHandler;
import org.apache.poi.EncryptedDocumentException;
import org.apache.poi.openxml4j.util.ZipEntrySource;

/** Validates only the new OTT route; existing ODT/ODS/ODP acceptance is unchanged. */
final class OttPackageGuard {
    static final class LimitReached extends IOException {}
    private static final String MIME="application/vnd.oasis.opendocument.text-template";
    private static final String MANIFEST="urn:oasis:names:tc:opendocument:xmlns:manifest:1.0";
    private static final String OFFICE="urn:oasis:names:tc:opendocument:xmlns:office:1.0";

    static void verify(File file) throws Exception {
        if(file.length()>64L*1024*1024)throw new LimitReached();
        try(var zip=GuardedZipSource.open(file.getPath())) {
            var names=new HashSet<String>();var entries=zip.getEntries();int count=0;
            while(entries.hasMoreElements()) {
                String name=entries.nextElement().getName();
                if(++count>1000 || name==null || name.isEmpty() || !names.add(name.toLowerCase(Locale.ROOT)))
                    throw new IOException("Ambiguous OTT package entries");
            }
            if(!Arrays.equals(bytes(zip,"mimetype",256),MIME.getBytes(StandardCharsets.US_ASCII)))
                throw new IOException("Not a text template");
            var manifest=new Manifest();parse(bytes(zip,"META-INF/manifest.xml",1024*1024),manifest);
            if(!manifest.root || !manifest.content)throw new IOException("Missing OTT content declaration");
            var content=new Content();parse(bytes(zip,"content.xml",16*1024*1024),content);
            if(!content.body || !content.text)throw new IOException("Missing OTT text body");
        }
    }
    private static byte[] bytes(ZipEntrySource zip,String name,int maximum) throws IOException {
        var entry=zip.getEntry(name);
        if(entry==null || entry.isDirectory() || !name.equals(entry.getName()))throw new IOException("Missing OTT part");
        if(entry.getSize()>maximum)throw new LimitReached();
        byte[] bytes;try(var input=zip.getInputStream(entry)) {bytes=input.readNBytes(maximum+1);}
        if(bytes.length>maximum)throw new LimitReached();return bytes;
    }
    private static void parse(byte[] bytes,DefaultHandler handler) throws Exception {
        var factory=SAXParserFactory.newInstance();factory.setNamespaceAware(true);
        factory.setFeature(XMLConstants.FEATURE_SECURE_PROCESSING,true);
        factory.setFeature("http://apache.org/xml/features/disallow-doctype-decl",true);
        factory.setFeature("http://xml.org/sax/features/external-general-entities",false);
        factory.setFeature("http://xml.org/sax/features/external-parameter-entities",false);
        factory.setFeature("http://apache.org/xml/features/nonvalidating/load-external-dtd",false);
        var parser=factory.newSAXParser();parser.setProperty(XMLConstants.ACCESS_EXTERNAL_DTD,"");
        parser.setProperty(XMLConstants.ACCESS_EXTERNAL_SCHEMA,"");
        try(var input=new ByteArrayInputStream(bytes)) {parser.parse(input,handler);}
        catch(SAXException error) {if(error.getException()!=null)throw error.getException();throw error;}
    }
    private abstract static class Structure extends DefaultHandler {
        int depth,nodes;final String namespace,rootName;
        Structure(String namespace,String rootName) {this.namespace=namespace;this.rootName=rootName;}
        @Override public final void startElement(String uri,String local,String qName,Attributes a) throws SAXException {
            if(++depth>256 || ++nodes>200000)throw new SAXException(new LimitReached());
            if(a.getValue(XMLConstants.XML_NS_URI,"base")!=null)throw new SAXException("Unsupported XML base");
            if(depth==1 && (!namespace.equals(uri) || !rootName.equals(local)))throw new SAXException("Unexpected OTT root");
            start(uri,local,a);
        }
        void start(String uri,String local,Attributes a) throws SAXException {}
        @Override public void endElement(String uri,String local,String qName) {depth--;}
    }
    private static final class Manifest extends Structure {
        final Set<String> paths=new HashSet<>();boolean root,content;String current;
        Manifest() {super(MANIFEST,"manifest");}
        @Override void start(String uri,String local,Attributes a) throws SAXException {
            if(!MANIFEST.equals(uri))return;
            if(depth==2 && local.equals("file-entry")) {
                current=a.getValue(MANIFEST,"full-path");String type=a.getValue(MANIFEST,"media-type");
                if(current==null || type==null || paths.size()>=1000 || !paths.add(current))
                    throw new SAXException("Ambiguous OTT manifest");
                if(current.equals("/")) {if(!MIME.equals(type))throw new SAXException("Wrong template type");root=true;}
                if(current.equals("content.xml")) {if(!type.equals("text/xml"))throw new SAXException("Wrong content type");content=true;}
            }
            if(depth>2 && local.equals("encryption-data") && "content.xml".equals(current))
                throw new SAXException(new EncryptedDocumentException("Template body requires a password"));
        }
        @Override public void endElement(String uri,String local,String qName) {
            if(depth==2)current=null;super.endElement(uri,local,qName);
        }
    }
    private static final class Content extends Structure {
        boolean body,text;int bodyDepth;
        Content() {super(OFFICE,"document-content");}
        @Override void start(String uri,String local,Attributes a) throws SAXException {
            if(!OFFICE.equals(uri))return;
            if(local.equals("body")) {
                if(depth!=2 || body)throw new SAXException("Repeated OTT body");
                body=true;bodyDepth=depth;
            }
            if(local.equals("text")) {
                if(depth!=3 || bodyDepth!=2 || text)throw new SAXException("Repeated OTT text body");
                text=true;
            }
        }
        @Override public void endElement(String uri,String local,String qName) {
            if(depth==bodyDepth)bodyDepth=0;super.endElement(uri,local,qName);
        }
    }
    private OttPackageGuard() {}
}
