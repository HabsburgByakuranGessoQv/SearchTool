import java.io.*;
import java.net.URI;
import java.util.*;
import javax.xml.XMLConstants;
import javax.xml.parsers.SAXParserFactory;
import org.xml.sax.*;
import org.xml.sax.helpers.DefaultHandler;
import org.apache.poi.openxml4j.util.ZipEntrySource;

/** Reads local XHTML spine items in order; images, scripts and other resources are not inspected. */
final class EpubExtractor {
    interface Sink { void emit(String kind, String text, String location) throws Exception; }
    static final class LimitReached extends IOException {}
    private static final String CONTAINER = "urn:oasis:names:tc:opendocument:xmlns:container";
    private static final String OPF = "http://www.idpf.org/2007/opf";
    private static final String XHTML = "http://www.w3.org/1999/xhtml";

    static void read(File input, int maximum, Sink sink) throws Exception {
        try (var zip = GuardedZipSource.open(input.getPath())) {
            var container = new Container();
            parse(zip, "META-INF/container.xml", container, true);
            if (container.root == null) throw new IOException("MissingPackage");
            var packagePath = resolve("", container.root);
            var contents = new PackageItems(packagePath);
            parse(zip, packagePath, contents, true);
            if (contents.spine.isEmpty()) throw new IOException("MissingSpine");
            int total = 0, section = 0;
            for (var id : contents.spine) {
                var selected = contents.chapter(id);
                var chapter = selected.item();
                var location = "第 " + (section + 1) + " 节" + (selected.fallback() ? "，声明的XHTML回退" : "");
                var body = new Body(maximum - total);
                try { parse(zip, resolve(contents.base, chapter.path()), body, false); }
                catch (Stopped limit) {
                    if (!body.text.isEmpty()) sink.emit("body", body.text.toString(), location);
                    throw new LimitReached();
                }
                if (!body.seenBody) throw new IOException("MissingChapterBody");
                section++;
                if (!body.text.isEmpty()) { sink.emit("body", body.text.toString(), location); total += body.text.length(); }
            }
        }
    }

    private static void parse(ZipEntrySource zip, String path, DefaultHandler handler, boolean noDoctype) throws Exception {
        var entry = zip.getEntry(path);
        if (entry == null || entry.isDirectory()) throw new IOException("MissingBookPart");
        var factory = SAXParserFactory.newInstance();
        factory.setNamespaceAware(true);
        factory.setFeature(XMLConstants.FEATURE_SECURE_PROCESSING, true);
        factory.setFeature("http://apache.org/xml/features/disallow-doctype-decl", noDoctype);
        factory.setFeature("http://xml.org/sax/features/external-general-entities", false);
        factory.setFeature("http://xml.org/sax/features/external-parameter-entities", false);
        factory.setFeature("http://apache.org/xml/features/nonvalidating/load-external-dtd", false);
        var parser = factory.newSAXParser();
        parser.setProperty(XMLConstants.ACCESS_EXTERNAL_DTD, "");
        parser.setProperty(XMLConstants.ACCESS_EXTERNAL_SCHEMA, "");
        parser.setProperty("http://www.oracle.com/xml/jaxp/properties/entityExpansionLimit", "1");
        try (var stream = zip.getInputStream(entry)) { parser.parse(stream, handler); }
        catch (SAXException error) { if (error.getException() != null) throw error.getException(); throw error; }
    }

    private static String resolve(String base, String href) throws IOException {
        try {
            var uri = new URI(href);
            if (uri.isAbsolute() || uri.getRawAuthority() != null || uri.getRawQuery() != null || uri.getRawFragment() != null)
                throw new IOException("ExternalBookReference");
            var path = uri.getPath();
            if (path == null || path.isEmpty() || path.startsWith("/") || path.contains("\\") || path.indexOf('\0') >= 0)
                throw new IOException("InvalidBookPath");
            var pieces = new ArrayDeque<String>();
            for (var part : (base + path).split("/")) {
                if (part.isEmpty() || part.equals(".")) continue;
                if (part.equals("..")) { if (pieces.isEmpty()) throw new IOException("BookPathOutsideArchive"); pieces.removeLast(); }
                else pieces.addLast(part);
            }
            if (pieces.isEmpty()) throw new IOException("InvalidBookPath");
            return String.join("/", pieces);
        } catch (java.net.URISyntaxException error) { throw new IOException("InvalidBookPath", error); }
    }

    private static final class Container extends DefaultHandler {
        String root;
        @Override public void startElement(String uri, String local, String qName, Attributes attributes) throws SAXException {
            if (CONTAINER.equals(uri) && "rootfile".equals(local) && root == null) root = attributes.getValue("full-path");
        }
    }
    private record Item(String path, String media, String fallback) {}
    private record Chapter(Item item, boolean fallback) {}
    private static final class PackageItems extends DefaultHandler {
        final Map<String, Item> items = new HashMap<>();
        final List<String> spine = new ArrayList<>();
        final String base;
        int depth,nodes,manifest,spineDepth;boolean seenManifest,seenSpine;
        PackageItems(String packagePath) { int slash = packagePath.lastIndexOf('/'); base = slash < 0 ? "" : packagePath.substring(0, slash + 1); }
        @Override public void startElement(String uri, String local, String qName, Attributes attributes) throws SAXException {
            if(++depth>256 || ++nodes>100000)throw new SAXException("PackageStructureLimit");
            if(depth==1 && (!OPF.equals(uri) || !"package".equals(local)))throw new SAXException("InvalidPackageRoot");
            if (!OPF.equals(uri)) return;
            if(depth==2 && "manifest".equals(local)) {
                if(seenManifest)throw new SAXException("DuplicateManifest");seenManifest=true;manifest=depth;return;
            }
            if(depth==2 && "spine".equals(local)) {
                if(seenSpine)throw new SAXException("DuplicateSpine");seenSpine=true;spineDepth=depth;return;
            }
            if ("item".equals(local)) {
                var id = attributes.getValue("id"); var href = attributes.getValue("href"); var media = attributes.getValue("media-type");
                var fallback=attributes.getValue("fallback");
                if (manifest==0 || depth!=manifest+1 || !identifier(id) || href == null || href.length()>32767 ||
                    media == null || media.length()>256 || fallback!=null && !identifier(fallback) || items.size() >= 1000)
                    throw new SAXException("InvalidManifest");
                if (items.putIfAbsent(id, new Item(href, media, fallback)) != null) throw new SAXException("DuplicateManifestId");
            } else if ("itemref".equals(local)) {
                var id = attributes.getValue("idref");
                if (spineDepth==0 || depth!=spineDepth+1 || !identifier(id) || spine.size() >= 1000) throw new SAXException("InvalidSpine");
                spine.add(id);
            }
        }
        @Override public void endElement(String uri,String local,String qName) {
            if(manifest==depth)manifest=0;if(spineDepth==depth)spineDepth=0;depth--;
        }
        private static boolean identifier(String value) {
            return value!=null && !value.isBlank() && value.length()<=1024 && value.codePoints().noneMatch(c -> Character.isWhitespace(c) || Character.isISOControl(c));
        }
        Chapter chapter(String id) throws IOException {
            var visited=new HashSet<String>();boolean fallback=false;
            for(int step=0;step<32;step++) {
                if(!visited.add(id))throw new IOException("CyclicSpineFallback");
                var item=items.get(id);if(item==null)throw new IOException("MissingSpineFallback");
                if("application/xhtml+xml".equals(item.media()))return new Chapter(item,fallback);
                if(item.fallback()==null)throw new IOException("UnsupportedSpineItem");
                id=item.fallback();fallback=true;
            }
            throw new IOException("SpineFallbackLimit");
        }
    }
    private static final class Stopped extends SAXException {}
    private static final class Body extends DefaultHandler {
        final StringBuilder text = new StringBuilder();
        final int maximum;
        int depth, bodyDepth, skippedDepth;
        boolean seenBody;
        Body(int maximum) { this.maximum = maximum; }
        @Override public void startElement(String uri, String local, String qName, Attributes attributes) throws SAXException {
            if (++depth > 256) throw new SAXException("XML nesting limit");
            if (XHTML.equals(uri) && "body".equals(local) && bodyDepth == 0) { bodyDepth = depth; seenBody = true; return; }
            if (bodyDepth == 0 || skippedDepth != 0) return;
            if (!XHTML.equals(uri) || local.equals("script") || local.equals("style") || local.equals("iframe") ||
                local.equals("object") || local.equals("svg") || attributes.getIndex("hidden") >= 0) { skippedDepth = depth; return; }
            if (local.equals("br") || block(local)) separator();
        }
        @Override public void characters(char[] value, int start, int length) throws SAXException {
            if (bodyDepth != 0 && skippedDepth == 0) append(new String(value, start, length));
        }
        @Override public void endElement(String uri, String local, String qName) throws SAXException {
            if (skippedDepth == depth) skippedDepth = 0;
            else if (bodyDepth != 0 && skippedDepth == 0 && XHTML.equals(uri) && block(local)) separator();
            if (bodyDepth == depth) bodyDepth = 0;
            depth--;
        }
        private static boolean block(String name) { return name.equals("p") || name.equals("div") || name.equals("section") ||
            name.equals("li") || name.equals("tr") || name.equals("h1") || name.equals("h2") || name.equals("h3") ||
            name.equals("h4") || name.equals("h5") || name.equals("h6"); }
        private void separator() throws SAXException { if (!text.isEmpty() && text.charAt(text.length() - 1) != '\n') append("\n"); }
        private void append(String value) throws SAXException {
            int available = maximum - text.length();
            if (value.length() <= available) { text.append(value); return; }
            int end = Math.max(0, available);
            if (end > 0 && Character.isHighSurrogate(value.charAt(end - 1)) && Character.isLowSurrogate(value.charAt(end))) end--;
            text.append(value, 0, end);
            throw new Stopped();
        }
    }
}
