import java.io.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.james.mime4j.codec.DecodeMonitor;
import org.apache.james.mime4j.codec.DecoderUtil;
import org.apache.james.mime4j.dom.field.ContentDispositionField;
import org.apache.james.mime4j.dom.field.ContentTypeField;
import org.apache.james.mime4j.field.DefaultFieldParser;
import org.apache.james.mime4j.parser.AbstractContentHandler;
import org.apache.james.mime4j.parser.MimeStreamParser;
import org.apache.james.mime4j.stream.BodyDescriptor;
import org.apache.james.mime4j.stream.Field;
import org.apache.james.mime4j.stream.MimeConfig;

/** Lists or extracts attachments from an immutable, staged local message. */
public final class MailAttachmentWorker {
    private static final long MAX_SOURCE = 128L * 1024 * 1024;
    private static final int MAX_PARTS = 256, MAX_NAME_CHARS = 1_000_000;

    public static void main(String[] args) throws Exception {
        OfflineNetworkGuard.requireInstalled();
        if ((args.length != 7 && args.length != 8) || !args[2].matches("[a-f0-9]{32}") ||
            !args[4].matches("[A-Fa-f0-9]{64}") || !(args[3].equals("list") || args[3].equals("extract") || args[3].equals("batch")) ||
            args[3].equals("batch") != (args.length == 8))
            throw new IllegalArgumentException("Invalid request");
        var input = Path.of(args[0]); var output = Path.of(args[1]); var id = args[2];
        if (!output.getFileName().toString().equals("result-" + id + ".json")) throw new IllegalArgumentException("Invalid output name");
        boolean batch = args[3].equals("batch");
        var selected = new TreeSet<Integer>();
        if (batch) {
            for (var value : args[5].split(",", -1)) {
                int index = Integer.parseInt(value);
                if (index < 0 || index >= MAX_PARTS || !selected.add(index)) throw new IllegalArgumentException("Invalid parts");
            }
        } else {
            int index = Integer.parseInt(args[5]);
            if (args[3].equals("list") && index != -1 || args[3].equals("extract") && (index < 0 || index >= MAX_PARTS))
                throw new IllegalArgumentException("Invalid part");
            if (index >= 0) selected.add(index);
        }
        long maximum = Long.parseLong(args[6]);
        long totalMaximum = batch ? Long.parseLong(args[7]) : MAX_SOURCE;
        if (maximum < 1 || maximum > MAX_SOURCE || totalMaximum < 1 || totalMaximum > MAX_SOURCE) throw new IllegalArgumentException("Invalid limits");
        var temporary = output.resolveSibling("attachment-" + id + ".part");
        var destination = output.resolveSibling("attachment-" + id + ".bin");
        var result = new LinkedHashMap<String,Object>();
        result.put("protocol", 1); result.put("requestId", id); result.put("terminal", true);
        var moved = new ArrayList<Path>();
        try {
            if (Files.size(input) > MAX_SOURCE || !hash(input).equalsIgnoreCase(args[4])) throw new IOException("SourceChanged");
            var handler = new Attachments(selected, maximum, totalMaximum, temporary, batch, id);
            boolean partial = false;
            if (input.getFileName().toString().toLowerCase(Locale.ROOT).endsWith(".msg")) {
                partial = MsgAttachmentReader.read(input, MAX_PARTS, handler::readPart);
            } else {
                var config = MimeConfig.custom().setStrictParsing(true).setMaxLineLen(65536).setMaxHeaderCount(256)
                    .setMaxHeaderLen(262144).setMaxTotalHeaderCount(2048).setMaxTotalHeaderLen(1048576)
                    .setMaxPartCount(MAX_PARTS).setMaxNestingDepth(16).setMaxContentLen(MAX_SOURCE).build();
                var parser = new MimeStreamParser(config, DecodeMonitor.STRICT, null);
                parser.setContentDecoding(true); parser.setNoRecurse(); parser.setContentHandler(handler);
                try (var stream = Files.newInputStream(input)) { parser.parse(stream); }
                partial = handler.partial;
            }
            if (!hash(input).equalsIgnoreCase(args[4])) throw new IOException("SourceChanged");
            if (!handler.extracted.equals(selected)) throw new IOException("MissingAttachment");
            if (!batch && !selected.isEmpty()) {
                Files.move(temporary, destination, StandardCopyOption.ATOMIC_MOVE);
                moved.add(destination);
                result.put("file", destination.getFileName().toString());
            }
            if (batch) for (int index : selected) {
                var part = output.resolveSibling("attachment-" + id + "-" + index + ".part");
                var file = output.resolveSibling("attachment-" + id + "-" + index + ".bin");
                Files.move(part, file, StandardCopyOption.ATOMIC_MOVE); moved.add(file);
            }
            result.put("sourceHash", args[4].toUpperCase(Locale.ROOT));
            result.put("entries", handler.entries); result.put("status", partial ? "partial" : "complete");
            if (partial) result.put("reason", "PartialInventory");
        } catch (Exception error) {
            Files.deleteIfExists(temporary);
            if (batch) for (int index : selected) Files.deleteIfExists(output.resolveSibling("attachment-" + id + "-" + index + ".part"));
            for (var file : moved) Files.deleteIfExists(file);
            result.put("status", "failed"); result.put("reason", "MailAttachmentReadFailed");
        }
        var jsonTemporary = output.resolveSibling(output.getFileName() + ".writing");
        try (var stream = Files.newOutputStream(jsonTemporary, StandardOpenOption.CREATE_NEW)) { new ObjectMapper().writeValue(stream, result); }
        Files.move(jsonTemporary, output, StandardCopyOption.ATOMIC_MOVE);
    }

    private static String hash(Path path) throws Exception {
        var digest = MessageDigest.getInstance("SHA-256");
        try (var stream = Files.newInputStream(path)) {
            byte[] buffer = new byte[65536]; int count;
            while ((count = stream.read(buffer)) != -1) digest.update(buffer, 0, count);
        }
        return HexFormat.of().withUpperCase().formatHex(digest.digest());
    }

    private static final class Part {
        final int index;
        boolean attachment, unavailable;
        String name;
        Part(int index) { this.index = index; }
    }

    private static final class Attachments extends AbstractContentHandler {
        final List<Map<String,Object>> entries = new ArrayList<>();
        final Deque<Part> parts = new ArrayDeque<>();
        final Set<Integer> selected, extracted = new HashSet<>();
        final long maximum, totalMaximum; final Path temporary; final boolean batch; final String id;
        int next, nameCharacters; long total, selectedTotal; boolean started, partial;
        Attachments(Set<Integer> selected, long maximum, long totalMaximum, Path temporary, boolean batch, String id) {
            this.selected = selected; this.maximum = maximum; this.totalMaximum = totalMaximum;
            this.temporary = temporary; this.batch = batch; this.id = id;
        }

        @Override public void startMessage() {
            if (started) throw new IllegalArgumentException("Nested message");
            started = true; parts.push(new Part(next++));
        }
        @Override public void startBodyPart() {
            if (next >= MAX_PARTS) throw new IllegalArgumentException("Too many parts");
            parts.push(new Part(next++));
        }
        @Override public void endBodyPart() { parts.pop(); }
        @Override public void field(Field field) {
            if (!field.getName().equalsIgnoreCase("Content-Disposition") && !field.getName().equalsIgnoreCase("Content-Type")) return;
            var part = parts.peek();
            try {
                var parsed = DefaultFieldParser.parse(field.getRaw(), DecodeMonitor.STRICT);
                if (!parsed.isValidField()) throw new IllegalArgumentException("Invalid MIME field");
                if (parsed instanceof ContentDispositionField disposition) {
                    part.attachment |= disposition.isAttachment();
                    var name = disposition.getFilename();
                    if (name == null && field.getBody().toLowerCase(Locale.ROOT).matches("(?s).*;\\s*filename(?:\\*\\d+\\*?|\\*)?\\s*=.*"))
                        throw new IllegalArgumentException("Unconfirmed attachment name");
                    if (name != null) { part.attachment = true; part.name = name; }
                } else if (parsed instanceof ContentTypeField type) {
                    var name = type.getParameter("name");
                    if (name == null && field.getBody().toLowerCase(Locale.ROOT).matches("(?s).*;\\s*name(?:\\*\\d+\\*?|\\*)?\\s*=.*"))
                        throw new IllegalArgumentException("Unconfirmed attachment name");
                    if (name != null) { part.attachment = true; if (part.name == null) part.name = name; }
                }
            } catch (org.apache.james.mime4j.MimeException | IllegalArgumentException error) { part.unavailable = true; partial = true; }
        }
        @Override public void startMultipart(BodyDescriptor descriptor) {
            if (parts.peek().attachment || parts.peek().unavailable) { parts.peek().unavailable = true; partial = true; }
        }
        @Override public void body(BodyDescriptor descriptor, InputStream stream) {
            var part = parts.peek();
            if (parts.stream().anyMatch(parent -> parent.unavailable || parent != part && parent.attachment)) { partial = true; return; }
            if (!part.attachment && !"message/rfc822".equalsIgnoreCase(descriptor.getMimeType())) return;
            var name = part.name == null || part.name.isEmpty() ? "未命名附件-" + part.index : part.name;
            try { readPart(part.index, name, stream); }
            catch (IOException | IllegalArgumentException error) { part.unavailable = true; partial = true; }
        }
        void readPart(int index, String name, InputStream stream) throws IOException {
            if (name.contains("=?")) name = DecoderUtil.decodeEncodedWords(name, DecodeMonitor.STRICT);
            if (name.isEmpty() || name.length() > 32767 || name.indexOf('\0') >= 0 || name.indexOf('\ufffd') >= 0) throw new IOException("Invalid name");
            if (name.length() > MAX_NAME_CHARS - nameCharacters) throw new IOException("Attachment name limit");
            nameCharacters += name.length();
            long length = 0; byte[] buffer = new byte[65536]; int count;
            boolean chosen = selected.contains(index);
            var outputPath = batch ? temporary.resolveSibling("attachment-" + id + "-" + index + ".part") : temporary;
            try (var output = chosen ? Files.newOutputStream(outputPath, StandardOpenOption.CREATE_NEW) : OutputStream.nullOutputStream()) {
                while ((count = stream.read(buffer)) != -1) {
                    if (count > maximum - length || count > MAX_SOURCE - total || chosen && count > totalMaximum - selectedTotal)
                        throw new IOException("Attachment limit");
                    output.write(buffer, 0, count); length += count; total += count;
                    if (chosen) selectedTotal += count;
                }
            }
            var entry = new LinkedHashMap<String,Object>();
            entry.put("index", index); entry.put("name", name); entry.put("size", length); entries.add(entry);
            if (chosen) {
                extracted.add(index);
                if (batch) entry.put("file", "attachment-" + id + "-" + index + ".bin");
            }
        }
    }
}
