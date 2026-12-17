import java.io.*;
import java.nio.ByteBuffer;
import java.nio.charset.*;
import java.util.*;
import org.apache.james.mime4j.codec.DecodeMonitor;
import org.apache.james.mime4j.codec.DecoderUtil;
import org.apache.james.mime4j.parser.AbstractContentHandler;
import org.apache.james.mime4j.parser.MimeStreamParser;
import org.apache.james.mime4j.stream.BodyDescriptor;
import org.apache.james.mime4j.stream.Field;
import org.apache.james.mime4j.stream.MimeConfig;
import org.jsoup.Jsoup;

/** Reads plain and HTML message parts without following external resources or attachments. */
final class MailExtractor {
    interface Sink { void emit(String kind, String text, String location) throws Exception; }
    private static final int MAX_BYTES = 4 * 1024 * 1024;

    static String htmlText(String text) {
        var document = Jsoup.parse(text);
        document.select("script,style,noscript,template,iframe,object,svg,[hidden]").remove();
        return document.body().wholeText();
    }

    static void read(File input, Sink sink) throws Exception {
        try (var stream = new FileInputStream(input)) { read(stream, sink); }
    }

    /** The caller owns the stream; parsing and field selection are identical to the standalone EML route. */
    static void read(InputStream input, Sink sink) throws Exception {
        var config = MimeConfig.custom().setStrictParsing(true).setMaxLineLen(65536)
            .setMaxHeaderCount(256).setMaxHeaderLen(262144).setMaxTotalHeaderCount(2048)
            .setMaxTotalHeaderLen(1048576).setMaxPartCount(256).setMaxNestingDepth(16)
            .setMaxContentLen(128L * 1024 * 1024).build();
        var parser = new MimeStreamParser(config, DecodeMonitor.STRICT, null);
        parser.setContentDecoding(true);
        parser.setNoRecurse();
        var result = new PlainMessage();
        parser.setContentHandler(result);
        parser.parse(input);
        var bodies = new ArrayList<String>();
        result.root.collect(bodies);
        if (bodies.isEmpty() && result.headers.isEmpty()) throw new IOException("MissingSupportedMessageContent");
        for (var header : result.headers) sink.emit("mailHeader", header.value(), header.location());
        for (var body : bodies) sink.emit("mailBody", body, "邮件正文");
    }

    private record Header(String value, String location) {}

    private static final class Part {
        final List<Part> children = new ArrayList<>();
        boolean attachment, alternative, html;
        String body;

        int quality() {
            if (attachment) return 0;
            int best = body == null ? 0 : html ? 1 : 2;
            for (var child : children) best = Math.max(best, child.quality());
            return best;
        }

        void collect(List<String> result) {
            if (attachment) return;
            if (body != null) result.add(body);
            if (alternative) {
                Part best = null;
                int quality = 0;
                for (var child : children) {
                    int candidate = child.quality();
                    if (candidate > quality) { best = child; quality = candidate; }
                }
                if (best != null) best.collect(result);
                return;
            }
            for (var child : children) {
                child.collect(result);
            }
        }
    }

    private static final class PlainMessage extends AbstractContentHandler {
        final Part root = new Part();
        final Deque<Part> parts = new ArrayDeque<>();
        final List<Header> headers = new ArrayList<>();
        boolean started, sawSubject;
        int decodedBytes;

        @Override public void startMessage() {
            if (started) throw new IllegalArgumentException("NestedMailNotYetSupported");
            started = true;
            parts.push(root);
        }

        @Override public void startBodyPart() {
            var child = new Part();
            parts.peek().children.add(child);
            parts.push(child);
        }

        @Override public void endBodyPart() { parts.pop(); }

        @Override public void field(Field field) {
            var part = parts.peek();
            if (parts.size() == 1) {
                var name = field.getName().toLowerCase(Locale.ROOT);
                var location = switch (name) {
                    case "subject" -> "邮件主题";
                    case "from" -> "邮件发件人";
                    case "to" -> "邮件收件人";
                    case "cc" -> "邮件抄送";
                    case "bcc" -> "邮件密送";
                    case "reply-to" -> "邮件回复地址";
                    case "date" -> "邮件日期";
                    default -> null;
                };
                if (location != null) {
                    if (name.equals("subject") && sawSubject) throw new IllegalArgumentException("DuplicateSubject");
                    if (name.equals("subject")) sawSubject = true;
                    var value = DecoderUtil.decodeEncodedWords(field.getBody(), DecodeMonitor.STRICT);
                    if (!value.isEmpty()) headers.add(new Header(value, location));
                }
            }
            if (field.getName().equalsIgnoreCase("Content-Disposition")) {
                var disposition = field.getBody().trim().toLowerCase(Locale.ROOT);
                if (!disposition.split(";", 2)[0].trim().equals("inline") || disposition.contains("filename")) part.attachment = true;
            }
            if (field.getName().equalsIgnoreCase("Content-Type") &&
                field.getBody().toLowerCase(Locale.ROOT).matches("(?s).*;\\s*name(?:\\*\\d+\\*?|\\*)?\\s*=.*")) part.attachment = true;
        }

        @Override public void startMultipart(BodyDescriptor descriptor) {
            parts.peek().alternative = "multipart/alternative".equalsIgnoreCase(descriptor.getMimeType());
        }

        @Override public void body(BodyDescriptor descriptor, InputStream stream) throws IOException {
            boolean plain = "text/plain".equalsIgnoreCase(descriptor.getMimeType());
            boolean html = "text/html".equalsIgnoreCase(descriptor.getMimeType());
            if (parts.stream().anyMatch(part -> part.attachment) || !(plain || html)) return;
            var part = parts.peek();
            if (part.body != null) throw new IOException("DuplicateMailBody");
            var bytes = stream.readNBytes(MAX_BYTES - decodedBytes + 1);
            decodedBytes += bytes.length;
            if (decodedBytes > MAX_BYTES) throw new IOException("MailBodyTooLarge");
            var charset = descriptor.getCharset();
            try {
                var decoder = Charset.forName(charset == null ? "US-ASCII" : charset).newDecoder()
                    .onMalformedInput(CodingErrorAction.REPORT).onUnmappableCharacter(CodingErrorAction.REPORT);
                var text = decoder.decode(ByteBuffer.wrap(bytes)).toString();
                part.html = html;
                part.body = html ? htmlText(text) : text;
            } catch (IllegalArgumentException | CharacterCodingException error) { throw new IOException("MailEncodingInvalid", error); }
        }
    }
}
