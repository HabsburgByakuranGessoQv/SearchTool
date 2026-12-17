import java.io.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import org.apache.commons.compress.compressors.gzip.GzipCompressorInputStream;
import org.apache.commons.compress.compressors.bzip2.BZip2CompressorInputStream;
import org.tukaani.xz.XZInputStream;

/** One explicitly named compressed TAR, staged only inside the owned worker directory. */
final class CompressedTarSource implements AutoCloseable {
    private static final long MAX_INPUT=4L*1024*1024*1024,MAX_EXPANDED=1024L*1024*1024;
    final Path path; final String sourceHash; private final boolean owned;
    private CompressedTarSource(Path path,String hash,boolean owned) {this.path=path;this.sourceHash=hash;this.owned=owned;}
    static CompressedTarSource open(Path input,Path output,String request,String expectedHash) throws Exception {
        String name=input.getFileName().toString().toLowerCase(Locale.ROOT);
        boolean gzip=name.endsWith(".tgz"),bzip=name.endsWith(".tbz2"),xz=name.endsWith(".txz");
        if(!gzip && !bzip && !xz)return new CompressedTarSource(input,null,false);
        if(Files.size(input)>MAX_INPUT)throw new IOException("ContentLimitReached");
        var digest=MessageDigest.getInstance("SHA-256");var buffer=new byte[65536];int count;String hash;
        var staged=output.resolveSibling("expanded-"+request+".tar.part");boolean created=false;
        try {
            try(var target=Files.newOutputStream(staged,StandardOpenOption.CREATE_NEW)) {
                created=true;
                try(var raw=new BufferedInputStream(new BoundedInput(Files.newInputStream(input),digest),65536);
                    InputStream decoded=gzip?new GzipCompressorInputStream(raw,true):
                        bzip?new BZip2CompressorInputStream(raw,true):new XZInputStream(raw,65536,true)) {
                    long total=0;
                    while((count=decoded.read(buffer))!=-1) {
                        if(count==0)throw new IOException("CorruptMember");
                        if(count>MAX_EXPANDED-total)throw new IOException("ContentLimitReached");
                        target.write(buffer,0,count);total+=count;
                    }
                    // The decoder verifies every stream; the TAR reader checks all trailing archive records.
                    if(total<1024 || total%512!=0)throw new IOException("CorruptMember");
                    if(raw.read()!=-1)throw new IOException("CorruptMember");
                    hash=HexFormat.of().withUpperCase().formatHex(digest.digest());
                    if(!hash.equalsIgnoreCase(expectedHash))throw new IOException("SourceChanged");
                }
            }
            return new CompressedTarSource(staged,hash,true);
        } catch(Exception failure) {
            if(created)try {Files.deleteIfExists(staged);}catch(IOException cleanup) {failure.addSuppressed(cleanup);}
            if(failure instanceof org.tukaani.xz.MemoryLimitException)throw new IOException("ContentLimitReached",failure);
            throw failure;
        }
    }
    private static final class BoundedInput extends FilterInputStream {
        private long count;private final MessageDigest digest;
        BoundedInput(InputStream input,MessageDigest digest) {super(input);this.digest=digest;}
        @Override public int read() throws IOException {
            int value=in.read();
            if(value!=-1) {if(++count>MAX_INPUT)throw new IOException("ContentLimitReached");digest.update((byte)value);}
            return value;
        }
        @Override public int read(byte[] bytes,int offset,int length) throws IOException {
            int read=in.read(bytes,offset,length);
            if(read>0) {if((count+=read)>MAX_INPUT)throw new IOException("ContentLimitReached");digest.update(bytes,offset,read);}
            return read;
        }
        @Override public long skip(long length) throws IOException {
            var buffer=new byte[8192];long skipped=0;
            while(skipped<length) {int read=read(buffer,0,(int)Math.min(buffer.length,length-skipped));if(read<0)break;if(read==0)throw new IOException("CorruptMember");skipped+=read;}
            return skipped;
        }
    }
    @Override public void close() throws IOException {if(owned)Files.deleteIfExists(path);}
}
