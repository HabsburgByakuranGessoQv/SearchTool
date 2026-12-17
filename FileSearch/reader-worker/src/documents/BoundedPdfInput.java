import java.io.File;
import java.io.IOException;
import java.io.RandomAccessFile;
import java.util.IdentityHashMap;
import java.util.Map;
import java.util.Objects;
import org.apache.pdfbox.io.RandomAccessRead;
import org.apache.pdfbox.io.RandomAccessReadView;

// Candidate only. The host must pin the same staged file and its parent chain
// until the worker is confirmed stopped; this class cannot establish identity.
final class BoundedPdfInput implements RandomAccessRead {
    private static final long MAX_SOURCE = 128L * 1024 * 1024;
    private static final int PAGE_SIZE = 4096;
    private final File path;
    private final RandomAccessFile file;
    private final long length;
    private final byte[] page = new byte[PAGE_SIZE];
    private final Map<Thread, BoundedPdfInput> viewInputs = new IdentityHashMap<>();
    private long position, pageStart = -1;
    private int pageLength;
    private boolean closed;

    BoundedPdfInput(File path) throws IOException {
        this(path, new RandomAccessFile(path, "r"));
    }

    // Package-local seam for an isolated deterministic read-failure test.
    BoundedPdfInput(File path, RandomAccessFile opened) throws IOException {
        this.path = Objects.requireNonNull(path);
        Objects.requireNonNull(opened);
        try {
            long size = opened.length();
            if (size < 0 || size > MAX_SOURCE) throw new IOException("PDF input exceeds its limit.");
            this.length = size;
            this.file = opened;
        } catch (IOException | RuntimeException | Error error) {
            try { opened.close(); } catch (IOException close) { error.addSuppressed(close); }
            throw error;
        }
    }

    @Override public synchronized int read() throws IOException {
        checkOpen();
        if (position >= length) return -1;
        loadPage();
        return page[(int)(position++ - pageStart)] & 255;
    }

    @Override public synchronized int read(byte[] target, int offset, int count) throws IOException {
        Objects.checkFromIndexSize(offset, count, target.length);
        checkOpen();
        if (count == 0) return 0;
        if (position >= length) return -1;
        int total = 0;
        while (total < count && position < length) {
            loadPage();
            int index = (int)(position - pageStart);
            int take = Math.min(count - total, pageLength - index);
            if (take <= 0) throw new IOException("PDF input changed while reading.");
            System.arraycopy(page, index, target, offset + total, take);
            position += take; total += take;
        }
        return total;
    }

    private void loadPage() throws IOException {
        long start = position - position % PAGE_SIZE;
        if (start == pageStart) return;
        if (file.length() != length) throw new IOException("PDF input size changed while reading.");
        // A partial read can overwrite the shared page before it throws. Never
        // leave the old page marked valid while filling the replacement.
        pageStart = -1;
        pageLength = 0;
        file.seek(start);
        int needed = (int)Math.min(PAGE_SIZE, length - start), done = 0;
        while (done < needed) {
            int n = file.read(page, done, needed - done);
            if (n <= 0) throw new IOException("PDF input ended while reading.");
            done += n;
        }
        pageStart = start; pageLength = done;
    }

    @Override public synchronized long getPosition() throws IOException { checkOpen(); return position; }
    @Override public synchronized void seek(long next) throws IOException {
        checkOpen();
        if (next < 0) throw new IOException("Invalid PDF position.");
        position = Math.min(next, length);
    }
    @Override public synchronized long length() throws IOException { checkOpen(); return length; }
    @Override public synchronized boolean isEOF() throws IOException { checkOpen(); return position >= length; }
    @Override public synchronized boolean isClosed() { return closed; }

    @Override public synchronized RandomAccessReadView createView(long start, long count) throws IOException {
        checkOpen();
        if (start < 0 || count < 0 || start > length || count > length - start)
            throw new IOException("Invalid PDF view.");
        Thread thread = Thread.currentThread();
        BoundedPdfInput copy = viewInputs.get(thread);
        if (copy == null || copy.isClosed()) {
            copy = new BoundedPdfInput(path);
            if (copy.length != length) { copy.close(); throw new IOException("PDF input size changed."); }
            viewInputs.put(thread, copy);
        }
        return new RandomAccessReadView(copy, start, count);
    }

    @Override public synchronized void close() throws IOException {
        if (closed) return;
        closed = true;
        IOException failure = null;
        for (BoundedPdfInput copy : viewInputs.values()) {
            try { copy.close(); }
            catch (IOException error) { if (failure == null) failure = error; else failure.addSuppressed(error); }
        }
        viewInputs.clear();
        try { file.close(); }
        catch (IOException error) { if (failure == null) failure = error; else failure.addSuppressed(error); }
        if (failure != null) throw failure;
    }

    private void checkOpen() throws IOException { if (closed) throw new IOException("PDF input is closed."); }
}
