import java.io.*;
import java.nio.charset.StandardCharsets;
import javax.swing.text.*;
import javax.swing.text.rtf.RTFEditorKit;

/** Reads visible RTF text in the existing isolated worker; objects are not inspected. */
final class RtfExtractor {
    interface Sink { void emit(String kind, String text, String location) throws Exception; }
    static final class LimitReached extends IOException {}

    static void read(File input, int maximum, Sink sink) throws Exception {
        try (var stream = new BufferedInputStream(new FileInputStream(input))) { read(stream,maximum,sink); }
    }

    /** The caller owns this stream. The standalone file route keeps its previous lifetime and text policy. */
    static void read(InputStream input, int maximum, Sink sink) throws Exception {
        var stream=input.markSupported()?input:new BufferedInputStream(input);
        stream.mark(5);
        if (!"{\\rtf".equals(new String(stream.readNBytes(5), StandardCharsets.US_ASCII)))
            throw new IOException("InvalidRtf");
        stream.reset();
        var kit = new RTFEditorKit();
        var document = (AbstractDocument)kit.createDefaultDocument();
        var filter = new TextLimit(maximum);
        document.setDocumentFilter(filter);
        try { kit.read(stream, document, 0); }
        catch (IOException | BadLocationException error) { if (!filter.exceeded) throw error; }
        // Swing's RTFReader wraps the filter's BadLocationException in InternalError.
        // Only unwrap our own limit signal; unrelated VM errors must still escape.
        catch (InternalError error) {
            if (!filter.exceeded || error.getCause() != filter.limitError) throw error;
        }
        var text = document.getText(0, document.getLength());
        if (!text.isEmpty()) sink.emit("body", text, "正文");
        if (filter.exceeded) throw new LimitReached();
    }

    private static final class TextLimit extends DocumentFilter {
        private final int maximum;
        boolean exceeded;
        BadLocationException limitError;
        TextLimit(int maximum) { this.maximum = maximum; }
        @Override public void insertString(FilterBypass bypass, int offset, String text, AttributeSet attributes) throws BadLocationException {
            replace(bypass, offset, 0, text, attributes);
        }
        @Override public void replace(FilterBypass bypass, int offset, int length, String text, AttributeSet attributes) throws BadLocationException {
            if (text == null) { bypass.replace(offset, length, null, attributes); return; }
            int available = Math.max(0, maximum - (bypass.getDocument().getLength() - length));
            if (text.length() <= available) { bypass.replace(offset, length, text, attributes); return; }
            int end = Math.min(available, text.length());
            if (end > 0 && Character.isHighSurrogate(text.charAt(end - 1)) && Character.isLowSurrogate(text.charAt(end))) end--;
            bypass.replace(offset, length, text.substring(0, end), attributes);
            exceeded = true;
            limitError = new BadLocationException("ContentLimitReached", offset);
            throw limitError;
        }
    }
}
