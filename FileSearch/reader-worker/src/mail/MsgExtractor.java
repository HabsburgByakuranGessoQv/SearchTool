import java.io.*;
import java.nio.ByteBuffer;
import java.nio.charset.*;
import java.util.*;
import org.apache.poi.hsmf.MAPIMessage;
import org.apache.poi.hsmf.datatypes.Chunk;
import org.apache.poi.hsmf.datatypes.MAPIProperty;
import org.apache.poi.hsmf.datatypes.PropertyValue;
import org.apache.poi.hsmf.datatypes.StringChunk;
import org.apache.poi.hsmf.datatypes.Types;
import org.apache.poi.poifs.filesystem.POIFSFileSystem;
import org.apache.poi.util.CodePageUtil;

/** Reads verified Unicode MSG headers and body; attachments stay separate. */
final class MsgExtractor {
    interface Sink { void emit(String kind, String text, String location) throws Exception; }

    static void read(File input, Sink sink) throws Exception {
        boolean volumeGuid = input.getPath().regionMatches(true, 0, "\\\\?\\Volume{", 0, 11);
        try (var source = volumeGuid ? new RandomAccessFile(input, "r") : null;
             var file = source == null ? new POIFSFileSystem(input, true) : new POIFSFileSystem(source.getChannel(), true, false);
             var message = new MAPIMessage(file)) {
            if (message.has7BitEncodingStrings()) setVerifiedLegacyEncoding(message);
            message.setReturnNullOnMissingChunk(true);
            int count = 0;
            count += emit(sink, message.getSubject(), "邮件主题");
            count += emit(sink, message.getDisplayFrom(), "邮件发件人");
            count += emit(sink, message.getDisplayTo(), "邮件收件人");
            count += emit(sink, message.getDisplayCC(), "邮件抄送");
            count += emit(sink, message.getDisplayBCC(), "邮件密送");
            var body = message.getTextBody();
            if (body == null || body.isEmpty()) {
                var html = verifiedHtml(message);
                if (html != null) body = MailExtractor.htmlText(html);
            }
            if (body != null && !body.isEmpty()) {
                if (body.indexOf('\ufffd') >= 0) throw new IOException("UnconfirmedMailEncoding");
                sink.emit("mailBody", body, "邮件正文"); count++;
            }
            if (count == 0) throw new IOException("MissingSupportedMessageContent");
        }
    }

    private static void setVerifiedLegacyEncoding(MAPIMessage message) throws IOException {
        var chunks = new ArrayList<Chunk>();
        Collections.addAll(chunks, message.getMainChunks().getChunks());
        if (message.getNameIdChunks() != null) Collections.addAll(chunks, message.getNameIdChunks().getChunks());
        for (var recipient : message.getRecipientDetailsChunks()) Collections.addAll(chunks, recipient.getAll());
        Charset charset = messageCharset(message);
        for (var chunk : chunks) {
            if (!(chunk instanceof StringChunk text) || chunk.getType() != Types.ASCII_STRING) continue;
            validateLegacyString(text, charset);
        }
        message.set7BitEncoding(charset.name());
    }

    static Charset messageCharset(MAPIMessage message) throws IOException {
        var values = message.getMainChunks().getProperties().get(MAPIProperty.MESSAGE_CODEPAGE);
        Charset charset = null;
        if (values != null) {
            if (values.size() != 1 || !(values.get(0) instanceof PropertyValue.LongPropertyValue codepage) || codepage.getValue() == null)
                throw new IOException("UnconfirmedMailEncoding");
            try { charset = Charset.forName(CodePageUtil.codepageToEncoding(codepage.getValue(), true)); }
            catch (UnsupportedEncodingException | IllegalArgumentException error) { throw new IOException("UnconfirmedMailEncoding", error); }
        }
        return charset == null ? StandardCharsets.US_ASCII : charset;
    }

    static String verifiedAttachmentName(StringChunk text, Charset charset) throws IOException {
        if (text == null) return null;
        if (text.getType() == Types.ASCII_STRING) {
            validateLegacyString(text, charset);
            text.set7BitEncoding(charset.name());
        }
        return text.getValue();
    }

    private static void validateLegacyString(StringChunk text, Charset charset) throws IOException {
        var raw = text.getRawValue();
        if (raw == null) throw new IOException("UnconfirmedMailEncoding");
        try { charset.newDecoder().onMalformedInput(CodingErrorAction.REPORT).onUnmappableCharacter(CodingErrorAction.REPORT)
            .decode(ByteBuffer.wrap(raw)); }
        catch (CharacterCodingException error) { throw new IOException("UnconfirmedMailEncoding", error); }
    }

    private static String verifiedHtml(MAPIMessage message) throws Exception {
        var chunks = message.getMainChunks();
        var binary = chunks.getHtmlBodyChunkBinary();
        if (binary == null) return message.getHtmlBody();
        var values = chunks.getProperties().get(MAPIProperty.INTERNET_CPID);
        if (values == null || values.size() != 1 || !(values.get(0) instanceof PropertyValue.LongPropertyValue codepage)) return null;
        final Charset charset;
        try { charset = Charset.forName(CodePageUtil.codepageToEncoding(codepage.getValue(), true)); }
        catch (UnsupportedEncodingException | IllegalArgumentException error) { return null; }
        var bytes = binary.getValue();
        if (bytes.length > 4 * 1024 * 1024) throw new IOException("MailBodyTooLarge");
        try { return charset.newDecoder().onMalformedInput(CodingErrorAction.REPORT)
            .onUnmappableCharacter(CodingErrorAction.REPORT).decode(ByteBuffer.wrap(bytes)).toString(); }
        catch (CharacterCodingException error) { throw new IOException("UnconfirmedMailEncoding", error); }
    }

    private static int emit(Sink sink, String text, String location) throws Exception {
        if (text == null || text.isEmpty()) return 0;
        if (text.indexOf('\ufffd') >= 0) throw new IOException("UnconfirmedMailEncoding");
        sink.emit("mailHeader", text, location); return 1;
    }
}
