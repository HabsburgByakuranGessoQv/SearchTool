import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import org.apache.poi.EncryptedDocumentException;
import org.apache.poi.poifs.filesystem.DirectoryNode;
import org.apache.poi.poifs.filesystem.POIFSFileSystem;

/** Check the unencrypted binary Word header before constructing a document parser. */
final class LegacyDocProtection {
    static void verify(POIFSFileSystem file) throws IOException {
        DirectoryNode root = file.getRoot();
        boolean packageStream = root.hasEntry("EncryptedPackage"), encryptionInfo = root.hasEntry("EncryptionInfo");
        if (packageStream && encryptionInfo) throw new EncryptedDocumentException("PasswordRequired");
        if (packageStream || encryptionInfo) throw new IOException("Incomplete encryption metadata");
        if (!root.hasEntry("WordDocument")) throw new IOException("WordDocument stream is missing");
        try (InputStream input = root.createDocumentInputStream("WordDocument")) {
            byte[] header = input.readNBytes(32);
            if (header.length != 32) throw new EOFException("Incomplete Word header");
            int signature = (header[0] & 255) | (header[1] & 255) << 8;
            if (signature == 0xa5dc) throw new UnsupportedLegacyWordException();
            if (signature != 0xa5ec) throw new IOException("Invalid Word header");
            if ((header[11] & 1) != 0) throw new EncryptedDocumentException("PasswordRequired");
            int version = (header[2] & 255) | (header[3] & 255) << 8;
            if (version < 0x00c1) throw new UnsupportedLegacyWordException();
        }
    }
    private LegacyDocProtection() {}
}
final class UnsupportedLegacyWordException extends IOException {}
