import java.io.BufferedInputStream;
import java.io.FileInputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.RandomAccessFile;
import java.util.Enumeration;
import java.util.HashSet;
import java.util.Locale;
import java.util.Set;


import org.apache.poi.openxml4j.exceptions.NotOfficeXmlFileException;
import org.apache.poi.openxml4j.exceptions.OLE2NotOfficeXmlFileException;
import org.apache.poi.poifs.filesystem.FileMagic;
import org.apache.commons.compress.archivers.zip.ZipArchiveEntry;
import org.apache.commons.compress.archivers.zip.ZipFile;
import org.apache.poi.openxml4j.opc.internal.ZipHelper;
import org.apache.poi.openxml4j.util.ZipArchiveThresholdInputStream;
import org.apache.poi.openxml4j.util.ZipEntrySource;
import org.apache.poi.openxml4j.util.ZipFileZipEntrySource;
import org.apache.poi.openxml4j.util.ZipInputStreamZipEntrySource;
import org.apache.poi.openxml4j.util.ZipSecureFile;

/** Candidate: the caller must keep the staged input and its path stable until close. */
final class GuardedZipSource extends ZipFileZipEntrySource {
    private GuardedZipSource(ZipFile zip) { super(zip); }

    static ZipEntrySource open(String input) throws IOException {
        checkLimits();
        checkMagic(input);
        RandomAccessFile file = new RandomAccessFile(input, "r");
        try {
            ZipReadChannel channel = new ZipReadChannel(file.getChannel());
            ZipFile zip;
            try {
                // The channel constructor leaves ownership with us when construction fails.
                zip = new ZipFile(channel, "staged input", "UTF-8", true, false);
            } catch (IOException error) {
                // A source I/O failure is not evidence of a damaged ZIP directory.
                if (channel.failure() != null || error.getSuppressed().length != 0) throw error;
                try { file.close(); }
                catch (IOException closeFailure) { error.addSuppressed(closeFailure); throw error; }
                try { return openStream(input); }
                catch (IOException | RuntimeException | Error fallbackFailure) {
                    fallbackFailure.addSuppressed(error);
                    throw fallbackFailure;
                }
            }
            try {
                validateEntries(zip);
                return new GuardedZipSource(zip);
            } catch (IOException | RuntimeException | Error failure) {
                try { zip.close(); } catch (IOException | RuntimeException closeFailure) { failure.addSuppressed(closeFailure); }
                throw failure;
            }
        } catch (IOException | RuntimeException | Error failure) {
            try { file.close(); } catch (IOException | RuntimeException closeFailure) { failure.addSuppressed(closeFailure); }
            throw failure;
        }
    }

    private static void checkMagic(String input) throws IOException {
        try (InputStream stream = new BufferedInputStream(new FileInputStream(input))) {
            FileMagic magic = FileMagic.valueOf(stream);
            if (magic == FileMagic.OLE2) throw new OLE2NotOfficeXmlFileException("Not an OOXML file");
            if (magic == FileMagic.XML) throw new NotOfficeXmlFileException("Not an OOXML file");
        }
    }
    private static ZipEntrySource openStream(String input) throws IOException {
        checkLimits();
        // Match POI's original in-memory fallback; do not create temporary files.
        if (ZipInputStreamZipEntrySource.getThresholdBytesForTempFiles() != -1)
            throw new IOException("ZIP stream temporary files are not allowed");
        FileInputStream file = new FileInputStream(input);
        try {
            ZipArchiveThresholdInputStream guarded = ZipHelper.openZipStream(file);
            try { return new ZipInputStreamZipEntrySource(guarded); }
            catch (IOException | RuntimeException | Error failure) {
                try { guarded.close(); } catch (IOException | RuntimeException closeFailure) { failure.addSuppressed(closeFailure); }
                throw failure;
            }
        } catch (IOException | RuntimeException | Error failure) {
            try { file.close(); } catch (IOException | RuntimeException closeFailure) { failure.addSuppressed(closeFailure); }
            throw failure;
        }
    }

    private static void checkLimits() throws IOException {
        if (!(ZipSecureFile.getMinInflateRatio() >= 0.01)
                || ZipSecureFile.getMaxEntrySize() > 32L * 1024 * 1024
                || ZipSecureFile.getGraceEntrySize() > 100L * 1024
                || ZipSecureFile.getMaxFileCount() > 1000)
            throw new IOException("ZIP security limits are not configured");
    }

    private static void validateEntries(ZipFile zip) throws IOException {
        Set<String> names = new HashSet<>();
        Enumeration<ZipArchiveEntry> entries = zip.getEntries();
        while (entries.hasMoreElements()) {
            String name = entries.nextElement().getName();
            if (name == null || name.isEmpty() || !names.add(name.toLowerCase(Locale.ROOT)))
                throw new IOException("Invalid or duplicate ZIP entry name");
            if (names.size() > ZipSecureFile.getMaxFileCount())
                throw new IOException("ZIP entry count limit reached");
        }
    }

    @Override public InputStream getInputStream(ZipArchiveEntry entry) throws IOException {
        InputStream input = super.getInputStream(entry);
        if (input == null) throw new IOException("ZIP entry is unavailable");
        try { return new ZipArchiveThresholdInputStream(input); }
        catch (RuntimeException | Error failure) {
            try { input.close(); } catch (IOException | RuntimeException closeFailure) { failure.addSuppressed(closeFailure); }
            throw failure;
        }
    }
}
