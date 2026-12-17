import java.io.*;
import java.nio.file.Path;
import org.apache.poi.hsmf.MAPIMessage;
import org.apache.poi.hsmf.datatypes.StringChunk;
import org.apache.poi.hsmf.datatypes.Types;
import org.apache.poi.poifs.filesystem.POIFSFileSystem;

/** Reads ordinary by-value MSG attachments; embedded messages remain unsupported. */
final class MsgAttachmentReader {
    interface Sink { void accept(int index, String name, InputStream stream) throws Exception; }

    static boolean read(Path input, int maximumParts, Sink sink) throws Exception {
        var path = input.toFile();
        boolean volumeGuid = path.getPath().regionMatches(true, 0, "\\\\?\\Volume{", 0, 11);
        try (var source = volumeGuid ? new RandomAccessFile(path, "r") : null;
             var file = source == null ? new POIFSFileSystem(path, true) : new POIFSFileSystem(source.getChannel(), true, false);
             var message = new MAPIMessage(file)) {
            var attachments = message.getAttachmentFiles();
            if (attachments.length > maximumParts) throw new IOException("Too many attachments");
            boolean partial = false;
            for (int index = 0; index < attachments.length; index++) {
                try {
                    var attachment = attachments[index];
                    if (attachment.isEmbeddedMessage() || attachment.getAttachData() == null) throw new IOException("Unsupported attachment");
                    var name = name(message, attachment.getAttachLongFileName());
                    if (name == null || name.isEmpty()) name = name(message, attachment.getAttachFileName());
                    if (name == null || name.isEmpty()) name = name(message, attachment.getAttachDisplayName());
                    if (name == null || name.isEmpty()) name = "未命名附件-" + index;
                    var bytes = attachment.getAttachData().getValue();
                    if (bytes == null) throw new IOException("Missing attachment bytes");
                    try (var stream = new ByteArrayInputStream(bytes)) { sink.accept(index, name, stream); }
                } catch (IOException | IllegalArgumentException error) { partial = true; }
            }
            return partial;
        }
    }

    private static String name(MAPIMessage message, StringChunk chunk) throws IOException {
        if (chunk == null) return null;
        var charset = chunk.getType() == Types.ASCII_STRING ? MsgExtractor.messageCharset(message) : java.nio.charset.StandardCharsets.US_ASCII;
        return MsgExtractor.verifiedAttachmentName(chunk, charset);
    }
}
