import java.io.*;
import com.pff.PSTFileContent;

/** Read-only, finite random access for the pinned PST library, including swallowed I/O-limit detection. */
final class BoundedPstInput extends PSTFileContent implements AutoCloseable {
    static final class LimitReached extends IOException {}
    private final RandomAccessFile input;
    private final long length;
    private long bytes;
    private int operations;
    private boolean exhausted,closed;
    private IOException readFailure;
    BoundedPstInput(File source) throws IOException {
        input=new RandomAccessFile(source,"r");
        try {
            length=input.length();
            if(length>128L*1024*1024)throw new LimitReached();
            if(length<564)throw new IOException("Incomplete PST header");
            byte[] header=new byte[12];input.readFully(header);input.seek(0);
            if(header[0]!='!' || header[1]!='B' || header[2]!='D' || header[3]!='N' ||
                (header[10]&255)!=23 || header[11]!=0)throw new IOException("Only classic Unicode PST is supported");
        } catch(IOException | RuntimeException failure) {
            try {input.close();}catch(IOException close) {failure.addSuppressed(close);}throw failure;
        }
    }
    private void charge(int size) throws IOException {
        if(closed)throw new IOException("PST input is closed");
        if(++operations>2000000 || size>16*1024*1024 || size>1024L*1024*1024-bytes) {
            exhausted=true;throw new LimitReached();
        }
        bytes+=size;
    }
    void confirmBudget() throws IOException {
        if(exhausted)throw new LimitReached();
        if(readFailure!=null)throw new IOException("PST input was not fully confirmed",readFailure);
    }
    private IOException failed(IOException error) {readFailure=error;return error;}
    @Override public void seek(long position) throws IOException {
        charge(0);
        try {if(position<0 || position>length)throw new IOException("PST offset is outside source");input.seek(position);}
        catch(IOException error) {throw failed(error);}
    }
    @Override public long getFilePointer() throws IOException {charge(0);try {return input.getFilePointer();}catch(IOException error) {throw failed(error);}}
    @Override public int read() throws IOException {
        charge(1);try {int value=input.read();if(value<0)throw new EOFException();return value;}
        catch(IOException error) {throw failed(error);}
    }
    @Override public int read(byte[] value) throws IOException {
        if(value.length==0)return 0;charge(value.length);
        try {int count=input.read(value);if(count<0)throw new EOFException();return count;}
        catch(IOException error) {throw failed(error);}
    }
    @Override public byte readByte() throws IOException {return (byte)read();}
    @Override public void close() throws IOException {if(!closed) {closed=true;input.close();}}
}

