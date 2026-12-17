import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.channels.NonWritableChannelException;
import java.nio.channels.SeekableByteChannel;

/** Tracks failures thrown by the actual channel while Commons parses the ZIP. */
final class ZipReadChannel implements SeekableByteChannel {
    private final SeekableByteChannel source;
    private IOException failure;
    ZipReadChannel(SeekableByteChannel source) { this.source = source; }
    IOException failure() { return failure; }
    @Override public int read(ByteBuffer buffer) throws IOException {
        try { return source.read(buffer); } catch (IOException e) { failure = e; throw e; }
    }
    @Override public long position() throws IOException {
        try { return source.position(); } catch (IOException e) { failure = e; throw e; }
    }
    @Override public SeekableByteChannel position(long position) throws IOException {
        try { source.position(position); return this; } catch (IOException e) { failure = e; throw e; }
    }
    @Override public long size() throws IOException {
        try { return source.size(); } catch (IOException e) { failure = e; throw e; }
    }
    @Override public int write(ByteBuffer buffer) { throw new NonWritableChannelException(); }
    @Override public SeekableByteChannel truncate(long size) { throw new NonWritableChannelException(); }
    @Override public boolean isOpen() { return source.isOpen(); }
    @Override public void close() throws IOException {
        try { source.close(); } catch (IOException e) { failure = e; throw e; }
    }
}
