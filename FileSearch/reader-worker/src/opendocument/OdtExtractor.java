import java.io.*;
import javax.xml.XMLConstants;
import javax.xml.parsers.SAXParserFactory;
import org.xml.sax.*;
import org.xml.sax.helpers.DefaultHandler;

/** Reads paragraph text only; embedded objects, notes and other ODF parts are not inspected. */
final class OdtExtractor {
    interface Sink { void emit(String kind, String text, String location) throws Exception; }
    static final class LimitReached extends IOException {}
    private static final String OFFICE = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";
    private static final String TEXT = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private static final String DRAW = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
    private static final String PRESENTATION = "urn:oasis:names:tc:opendocument:xmlns:presentation:1.0";

    static void read(File input, int maximum, Sink sink) throws Exception {
        read(input, maximum, sink, false);
    }

    static void read(File input, int maximum, Sink sink, boolean slides) throws Exception {
        try (var zip = GuardedZipSource.open(input.getPath())) {
            var entry = zip.getEntry("content.xml");
            if (entry == null || entry.isDirectory()) throw new IOException("MissingContent");
            var factory = SAXParserFactory.newInstance();
            factory.setNamespaceAware(true);
            factory.setFeature("http://apache.org/xml/features/disallow-doctype-decl", true);
            factory.setFeature("http://xml.org/sax/features/external-general-entities", false);
            factory.setFeature("http://xml.org/sax/features/external-parameter-entities", false);
            factory.setFeature("http://apache.org/xml/features/nonvalidating/load-external-dtd", false);
            var parser = factory.newSAXParser();
            parser.setProperty(XMLConstants.ACCESS_EXTERNAL_DTD, "");
            parser.setProperty(XMLConstants.ACCESS_EXTERNAL_SCHEMA, "");
            var handler = new Paragraphs(maximum, sink, slides);
            try (var stream = zip.getInputStream(entry)) { parser.parse(stream, handler); }
            catch (Stopped limit) {
                try { handler.flush(); }
                catch (SAXException error) { if (error.getException() != null) throw error.getException(); throw error; }
                throw new LimitReached();
            }
            catch (SAXException error) {
                if (error.getException() != null) throw error.getException();
                throw error;
            }
            if (!handler.sawText) throw new IOException("MissingTextBody");
        }
    }

    private static final class Stopped extends SAXException {}
    private static final class Paragraphs extends DefaultHandler {
        private final int maximum;
        private final Sink sink;
        private final boolean slides;
        private final StringBuilder text = new StringBuilder();
        private int depth, bodyDepth, textDepth, pageDepth, slide, paragraphDepth, skippedDepth, total, paragraphs;
        boolean sawText;
        Paragraphs(int maximum, Sink sink, boolean slides) { this.maximum = maximum; this.sink = sink; this.slides = slides; }
        @Override public void startElement(String uri, String local, String qName, Attributes attributes) throws SAXException {
            if (++depth > 256) throw new SAXException("XML nesting limit");
            if (OFFICE.equals(uri) && "body".equals(local) && bodyDepth == 0) bodyDepth = depth;
            if (bodyDepth != 0 && OFFICE.equals(uri) && (slides ? "presentation" : "text").equals(local) && textDepth == 0) { textDepth = depth; sawText = true; }
            if (textDepth == 0) return;
            if (skippedDepth != 0) return;
            if (slides && DRAW.equals(uri) && "page".equals(local) && pageDepth == 0) { pageDepth = depth; slide++; }
            if (DRAW.equals(uri) && (!slides || local.equals("image") || local.equals("object") || local.equals("object-ole") || local.equals("plugin")) ||
                OFFICE.equals(uri) && "annotation".equals(local) || TEXT.equals(uri) && "note".equals(local) ||
                PRESENTATION.equals(uri) && "notes".equals(local)) { skippedDepth = depth; return; }
            if (slides && pageDepth == 0) return;
            if (TEXT.equals(uri) && ("p".equals(local) || "h".equals(local)) && paragraphDepth == 0) { paragraphDepth = depth; return; }
            if (paragraphDepth == 0 || !TEXT.equals(uri)) return;
            if ("tab".equals(local)) append("\t");
            else if ("line-break".equals(local)) append("\n");
            else if ("s".equals(local)) {
                String raw = attributes.getValue(TEXT, "c");
                int count;
                try { count = raw == null ? 1 : Integer.parseInt(raw); }
                catch (NumberFormatException error) { throw new SAXException("Invalid space count", error); }
                if (count < 1 || count > maximum) throw new Stopped();
                append(" ".repeat(count));
            }
        }
        @Override public void characters(char[] value, int start, int length) throws SAXException {
            if (paragraphDepth != 0 && skippedDepth == 0) append(new String(value, start, length));
        }
        @Override public void endElement(String uri, String local, String qName) throws SAXException {
            if (skippedDepth == depth) skippedDepth = 0;
            if (paragraphDepth == depth) { flush(); paragraphDepth = 0; }
            if (pageDepth == depth) pageDepth = 0;
            if (textDepth == depth) textDepth = 0;
            if (bodyDepth == depth) bodyDepth = 0;
            depth--;
        }
        private void append(String value) throws SAXException {
            int available = maximum - total - text.length();
            if (value.length() <= available) { text.append(value); return; }
            int end = Math.max(0, available);
            if (end > 0 && Character.isHighSurrogate(value.charAt(end - 1)) && Character.isLowSurrogate(value.charAt(end))) end--;
            text.append(value, 0, end);
            throw new Stopped();
        }
        void flush() throws SAXException {
            if (text.isEmpty()) return;
            try { sink.emit(slides ? "slideText" : "body", text.toString(), slides ? "第 " + slide + " 张幻灯片" : "第 " + (++paragraphs) + " 段"); }
            catch (Exception error) { throw new SAXException(error); }
            total += text.length();
            text.setLength(0);
        }
    }
}
