import java.io.*;
import java.nio.*;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;
import org.apache.poi.hmef.CompressedRTF;
import com.pff.PstPropertyReader;

/** Bounded MS-OXRTFCP framing. Only a conservative, ASCII/Unicode-escape RTF subset is confirmed. */
final class PstRtfBody {
    static PstPropertyReader.Text read(byte[] stored) {
        if(stored.length==0)return new PstPropertyReader.Text("",true);
        try {
            byte[] raw=expand(stored);validateRtf(raw);
            var text=new StringBuilder();
            try(var input=new ByteArrayInputStream(raw)) {
                RtfExtractor.read(input,1000000,(kind,value,location)->text.append(value));
            }
            if(text.indexOf("\0")>=0 || text.indexOf("\ufffd")>=0 || text.indexOf("\ufffe")>=0)
                return new PstPropertyReader.Text("",false);
            return new PstPropertyReader.Text(text.toString(),true);
        } catch(Exception invalid) {return new PstPropertyReader.Text("",false);}
    }
    static byte[] expand(byte[] stored) throws IOException {
        if(stored.length<16 || stored.length>2*1024*1024)throw new IOException("RTF storage limit");
        var header=ByteBuffer.wrap(stored).order(ByteOrder.LITTLE_ENDIAN);
        long packed=Integer.toUnsignedLong(header.getInt()),rawSize=Integer.toUnsignedLong(header.getInt());
        int magic=header.getInt(),checksum=header.getInt();
        if(packed!=stored.length-4L || rawSize>4*1024*1024)throw new IOException("Invalid RTF sizes");
        if(magic==0x414c454d) {
            if(checksum!=0 || rawSize!=stored.length-16)throw new IOException("Invalid uncompressed RTF frame");
            return Arrays.copyOfRange(stored,16,stored.length);
        }
        if(magic!=0x75465a4c || checksum!=crc(stored,16,stored.length))throw new IOException("Invalid compressed RTF frame");
        var dictionary=new byte[4096];var initialized=new boolean[4096];
        byte[] preload=CompressedRTF.LZW_RTF_PRELOAD.getBytes(StandardCharsets.US_ASCII);
        System.arraycopy(preload,0,dictionary,0,preload.length);Arrays.fill(initialized,0,preload.length,true);
        int cursor=preload.length,offset=16,written=0;var raw=new byte[(int)rawSize];
        while(offset<stored.length) {
            int flags=stored[offset++]&255;
            for(int bit=0;bit<8;bit++) {
                if(offset>=stored.length)throw new EOFException("Missing RTF termination");
                if((flags&(1<<bit))==0) {
                    if(written==raw.length)throw new IOException("Extra RTF literal");
                    byte value=stored[offset++];raw[written++]=value;dictionary[cursor]=value;
                    initialized[cursor]=true;cursor=(cursor+1)&4095;
                } else {
                    if(stored.length-offset<2)throw new EOFException("Incomplete RTF reference");
                    int first=stored[offset++]&255,second=stored[offset++]&255;
                    int reference=(first<<4)|(second>>>4),count=(second&15)+2;
                    if(reference==cursor) {
                        if(written!=raw.length || offset!=stored.length || (flags>>>(bit+1))!=0)
                            throw new IOException("Invalid RTF termination");
                        return raw;
                    }
                    if(count>raw.length-written)throw new IOException("RTF reference exceeds size");
                    for(int i=0;i<count;i++) {
                        int at=(reference+i)&4095;if(!initialized[at])throw new IOException("Uninitialized RTF reference");
                        byte value=dictionary[at];raw[written++]=value;dictionary[cursor]=value;
                        initialized[cursor]=true;cursor=(cursor+1)&4095;
                    }
                }
            }
        }
        throw new EOFException("Missing RTF termination");
    }
    // RTF compression uses the reflected polynomial with initial zero and no final complement.
    static int crc(byte[] bytes,int start,int end) {
        int value=0;
        for(int i=start;i<end;i++) {value^=bytes[i]&255;for(int bit=0;bit<8;bit++)value=(value>>>1)^((value&1)==0?0:0xedb88320);}
        return value;
    }
    static void validateRtf(byte[] raw) throws IOException {
        if(raw.length<7 || !new String(raw,0,6,StandardCharsets.US_ASCII).equals("{\\rtf1"))throw new IOException("Missing RTF marker");
        int depth=0;boolean ended=false;
        for(int at=0;at<raw.length;) {
            int value=raw[at++]&255;
            if(ended) {if(value!=9 && value!=10 && value!=13 && value!=32)throw new IOException("Trailing RTF data");continue;}
            if(value>127 || value==0)throw new IOException("Unconfirmed RTF character encoding");
            if(value=='{') {if(++depth>128)throw new IOException("RTF group limit");}
            else if(value=='}') {if(--depth<0)throw new IOException("Unbalanced RTF");if(depth==0)ended=true;}
            else if(value=='\\') {
                if(at==raw.length)throw new EOFException();
                int control=raw[at++]&255;
                if(control=='\'') {
                    if(raw.length-at<2)throw new EOFException();
                    int a=Character.digit((char)raw[at++],16),b=Character.digit((char)raw[at++],16);
                    if(a<0 || b<0 || ((a<<4)|b)>127)throw new IOException("Unconfirmed RTF hex encoding");
                } else if(control>='a' && control<='z' || control>='A' && control<='Z') {
                    int start=at-1;
                    while(at<raw.length && ((raw[at]>='a' && raw[at]<='z') || (raw[at]>='A' && raw[at]<='Z')))at++;
                    if(at-start>32)throw new IOException("RTF control limit");
                    String word=new String(raw,start,at-start,StandardCharsets.US_ASCII);
                    boolean negative=at<raw.length && raw[at]=='-';if(negative)at++;
                    int digits=0;long number=0;
                    while(at<raw.length && raw[at]>='0' && raw[at]<='9') {
                        if(++digits>9)throw new IOException("RTF parameter limit");number=number*10+raw[at++]-'0';
                    }
                    if(at<raw.length && raw[at]==' ')at++;
                    if(word.equals("u") && (digits==0 || number>(negative?32768:32767)) ||
                        word.equals("uc") && (negative || digits==0 || number>16) ||
                        word.equals("rtf") && (negative || number!=1) ||
                        word.equals("fcharset") && (negative || number>1) ||
                        word.equals("cpg") && (negative || number!=1252))throw new IOException("Unsupported RTF character policy");
                    if(word.equals("bin")) {
                        if(negative || digits==0 || number>raw.length-at)throw new IOException("Invalid RTF binary span");at+=(int)number;
                    } else if(word.equals("ansicpg") && (negative || number!=1252) || word.equals("mac") || word.equals("pc") ||
                        word.equals("pca") || word.equals("fromhtml") || word.equals("htmltag") || word.equals("upr") || word.equals("ud"))
                        throw new IOException("Unsupported RTF text variant");
                } else if(control>127 || control==0)throw new IOException("Invalid RTF control");
            }
        }
        if(!ended || depth!=0)throw new IOException("Incomplete RTF groups");
    }
    private PstRtfBody() {}
}
