import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import org.apache.poi.EncryptedDocumentException;
import org.apache.poi.poifs.filesystem.DirectoryNode;
import org.apache.poi.poifs.filesystem.POIFSFileSystem;

/** Reject encrypted or structurally ambiguous workbooks before POI can decrypt them. */
final class LegacyXlsProtection {
    private static final int MAX_RECORDS = 1_000_000;
    private static final int FILE_PASS = 0x002f;

    static void verify(POIFSFileSystem file) throws IOException {
        DirectoryNode root = file.getRoot();
        boolean encryptedPackage = root.hasEntry("EncryptedPackage"), encryptionInfo = root.hasEntry("EncryptionInfo");
        if (encryptedPackage && encryptionInfo) throw new EncryptedDocumentException("PasswordRequired");
        if (encryptedPackage || encryptionInfo) throw new IOException("Incomplete encryption metadata");
        boolean workbook = root.hasEntry("Workbook"), book = root.hasEntry("Book");
        if (workbook == book) throw new IOException("Workbook stream is missing or ambiguous");
        try (InputStream input = root.createDocumentInputStream(workbook ? "Workbook" : "Book")) {
            for (int records = 0; ; records++) {
                byte[] header = input.readNBytes(4);
                if (header.length == 0) return;
                if (header.length != 4) throw new EOFException("Incomplete workbook record header");
                if (records >= MAX_RECORDS) throw new IOException("Workbook record limit reached");
                int kind = (header[0] & 255) | (header[1] & 255) << 8;
                int length = (header[2] & 255) | (header[3] & 255) << 8;
                if (kind == FILE_PASS) throw new EncryptedDocumentException("PasswordRequired");
                input.skipNBytes(length);
            }
        }
    }
    private LegacyXlsProtection() {}
}
