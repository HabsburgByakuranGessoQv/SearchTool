import java.io.*;
import java.util.*;
import javax.xml.XMLConstants;
import javax.xml.parsers.SAXParserFactory;
import org.xml.sax.*;
import org.xml.sax.helpers.DefaultHandler;

/** Reads ODS cells without evaluating formulas or inspecting embedded objects. */
final class OdsExtractor {
    interface Sink {
        void emit(String kind, String text, String location) throws Exception;
        void alternatives(String raw, String displayed, String location) throws Exception;
        void uncertainDisplay();
    }
    static final class LimitReached extends IOException {}
    private static final String OFFICE = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";
    private static final String TABLE = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";
    private static final String TEXT = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private static final String DRAW = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";

    static void read(File input, int maximum, Sink sink) throws Exception {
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
            var handler = new Cells(maximum, sink);
            try (var stream = zip.getInputStream(entry)) { parser.parse(stream, handler); }
            catch (Stopped limit) { throw new LimitReached(); }
            catch (SAXException error) { if (error.getException() != null) throw error.getException(); throw error; }
            if (!handler.sawSpreadsheet) throw new IOException("MissingSpreadsheetBody");
        }
    }

    private static final class Stopped extends SAXException {}
    private record Cell(long column, long repeat, String formula, String raw, String displayed) {}
    private static final class Cells extends DefaultHandler {
        private final int maximum;
        private final Sink sink;
        private final List<Cell> cells = new ArrayList<>();
        private final StringBuilder displayed = new StringBuilder();
        private int depth, bodyDepth, spreadsheetDepth, sheetDepth, rowDepth, cellDepth, paragraphDepth, skippedDepth, rowCharacters;
        private long row, column, rowRepeat, cellRepeat;
        private String sheet, formula, raw;
        private boolean hasParagraph;
        boolean sawSpreadsheet;
        Cells(int maximum, Sink sink) { this.maximum = maximum; this.sink = sink; }

        @Override public void startElement(String uri, String local, String qName, Attributes attributes) throws SAXException {
            if (++depth > 256) throw new SAXException("XML nesting limit");
            if (OFFICE.equals(uri) && "body".equals(local) && bodyDepth == 0) bodyDepth = depth;
            if (bodyDepth != 0 && OFFICE.equals(uri) && "spreadsheet".equals(local) && spreadsheetDepth == 0) { spreadsheetDepth = depth; sawSpreadsheet = true; }
            if (spreadsheetDepth == 0) return;
            if (skippedDepth != 0) return;
            if (DRAW.equals(uri) || OFFICE.equals(uri) && "annotation".equals(local) || TEXT.equals(uri) && "note".equals(local)) { skippedDepth = depth; return; }
            if (TABLE.equals(uri) && "table".equals(local) && sheetDepth == 0) {
                sheetDepth = depth; sheet = attributes.getValue(TABLE, "name");
                if (sheet == null || sheet.isEmpty() || sheet.length() > 1024) throw new SAXException("Invalid sheet name");
                row = 1; return;
            }
            if (sheetDepth == 0) return;
            if (TABLE.equals(uri) && "table-row".equals(local) && rowDepth == 0) {
                rowDepth = depth; rowRepeat = repeat(attributes, "number-rows-repeated");
                column = 1; rowCharacters = 0; cells.clear(); return;
            }
            if (rowDepth == 0) return;
            if (TABLE.equals(uri) && ("table-cell".equals(local) || "covered-table-cell".equals(local)) && cellDepth == 0) {
                cellDepth = depth; cellRepeat = repeat(attributes, "number-columns-repeated"); displayed.setLength(0); hasParagraph = false;
                formula = attributes.getValue(TABLE, "formula");
                String type = attributes.getValue(OFFICE, "value-type");
                raw = type == null ? null : switch (type) {
                    case "float", "percentage", "currency" -> attributes.getValue(OFFICE, "value");
                    case "boolean" -> attributes.getValue(OFFICE, "boolean-value");
                    case "date" -> attributes.getValue(OFFICE, "date-value");
                    case "time" -> attributes.getValue(OFFICE, "time-value");
                    case "string" -> attributes.getValue(OFFICE, "string-value");
                    default -> null;
                };
                return;
            }
            if (cellDepth == 0 || !TEXT.equals(uri)) return;
            if ("p".equals(local) && paragraphDepth == 0) {
                if (hasParagraph) append("\n");
                hasParagraph = true;
                paragraphDepth = depth; return;
            }
            if (paragraphDepth == 0) return;
            if ("tab".equals(local)) append("\t");
            else if ("line-break".equals(local)) append("\n");
            else if ("s".equals(local)) {
                long count = number(attributes.getValue(TEXT, "c"));
                if (count > maximum) throw new Stopped();
                append(" ".repeat((int)count));
            }
        }

        @Override public void characters(char[] text, int start, int length) throws SAXException {
            if (paragraphDepth != 0 && skippedDepth == 0) append(new String(text, start, length));
        }
        @Override public void endElement(String uri, String local, String qName) throws SAXException {
            if (skippedDepth == depth) skippedDepth = 0;
            if (paragraphDepth == depth) paragraphDepth = 0;
            if (cellDepth == depth) {
                var value = displayed.toString();
                long characters = (long)rowCharacters + value.length() + length(formula) + length(raw);
                if (characters > maximum || cells.size() >= 10000) throw new Stopped();
                rowCharacters = (int)characters;
                if (!value.isEmpty() || length(formula) != 0 || length(raw) != 0) cells.add(new Cell(column, cellRepeat, formula, raw, value));
                column = add(column, cellRepeat); cellDepth = 0;
            }
            if (rowDepth == depth) { emitRow(); row = add(row, rowRepeat); rowDepth = 0; }
            if (sheetDepth == depth) sheetDepth = 0;
            if (spreadsheetDepth == depth) spreadsheetDepth = 0;
            if (bodyDepth == depth) bodyDepth = 0;
            depth--;
        }
        private void emitRow() throws SAXException {
            if (cells.isEmpty()) return;
            for (long r = 0; r < rowRepeat; r++) for (var cell : cells) for (long c = 0; c < cell.repeat(); c++) {
                var location = sheet + " ! " + columnName(add(cell.column(), c)) + add(row, r);
                try {
                    // A stored value without saved display text may depend on an
                    // ODF number style we do not interpret. Keep the value for
                    // normal search, but do not certify its display for lines.
                    if (length(cell.raw()) != 0 && cell.displayed().isEmpty()) sink.uncertainDisplay();
                    if (length(cell.formula()) != 0) sink.emit("formula", cell.formula(), location + "，公式");
                    if (length(cell.raw()) != 0 && !cell.displayed().isEmpty() && !cell.raw().equals(cell.displayed()))
                        sink.alternatives(cell.raw(), cell.displayed(), location);
                    else if (length(cell.raw()) != 0) sink.emit("cachedValue", cell.raw(), location + "，已保存的值");
                    else if (!cell.displayed().isEmpty()) sink.emit("cell", cell.displayed(), location);
                } catch (Exception error) { throw new SAXException(error); }
            }
        }
        private void append(String value) throws SAXException {
            if ((long)rowCharacters + displayed.length() + value.length() > maximum) throw new Stopped();
            displayed.append(value);
        }
        private static int length(String value) { return value == null ? 0 : value.length(); }
        private static long repeat(Attributes attributes, String name) throws SAXException { return number(attributes.getValue(TABLE, name)); }
        private static long number(String value) throws SAXException {
            if (value == null) return 1;
            try { long number = Long.parseLong(value); if (number > 0) return number; }
            catch (NumberFormatException ignored) {}
            throw new SAXException("Invalid repetition count");
        }
        private static long add(long left, long right) throws SAXException {
            try { return Math.addExact(left, right); }
            catch (ArithmeticException error) { throw new SAXException("Spreadsheet position overflow", error); }
        }
        private static String columnName(long value) {
            var result = new StringBuilder();
            while (value > 0) { value--; result.append((char)('A' + value % 26)); value /= 26; }
            return result.reverse().toString();
        }
    }
}
