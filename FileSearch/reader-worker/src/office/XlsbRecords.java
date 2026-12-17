import java.io.*;
import java.nio.ByteBuffer;
import java.nio.charset.*;
import org.apache.poi.ss.util.NumberToTextConverter;

/** Bounded BIFF12 framing and scalar values for the XLSB adapter only. */
final class XlsbRecords {
    interface Sink { void record(int type,byte[] payload) throws Exception; }
    static final class LimitReached extends IOException {}

    static void read(InputStream input,int maximum,Sink sink) throws Exception {
        int consumed=0,records=0;
        while(true) {
            int first=input.read();if(first<0)return;
            if(++consumed>maximum || ++records>200000)throw new LimitReached();
            int type=first&127;
            if((first&128)!=0) {
                int second=required(input);consumed++;
                if(second==0 || (second&128)!=0)throw new IOException("Invalid BIFF12 record identity");
                type|=second<<7;
            }
            int length=0;
            for(int position=0;position<4;position++) {
                int value=required(input);consumed++;
                length|=(value&127)<<(position*7);
                if((value&128)==0) {
                    if(position>0 && value==0)throw new IOException("Noncanonical BIFF12 record length");
                    break;
                }
                if(position==3)throw new IOException("Invalid BIFF12 record length");
            }
            if(length>4*1024*1024 || length>maximum-consumed)throw new LimitReached();
            byte[] payload=input.readNBytes(length);
            if(payload.length!=length)throw new EOFException("Truncated BIFF12 record");
            consumed+=length;sink.record(type,payload);
        }
    }
    private static int required(InputStream input) throws IOException {
        int value=input.read();if(value<0)throw new EOFException("Truncated BIFF12 header");return value;
    }
    static final class Values {
        private final byte[] bytes;private int offset;
        Values(byte[] bytes) {this.bytes=bytes;}
        int remaining() {return bytes.length-offset;}
        private void require(int length) throws IOException {
            if(length<0 || length>remaining())throw new EOFException("Truncated BIFF12 value");
        }
        int byteValue() throws IOException {require(1);return bytes[offset++]&255;}
        int uint16() throws IOException {int low=byteValue();return low|(byteValue()<<8);}
        long uint32() throws IOException {
            require(4);long value=(bytes[offset]&255L)|((bytes[offset+1]&255L)<<8)|
                ((bytes[offset+2]&255L)<<16)|((bytes[offset+3]&255L)<<24);offset+=4;return value;
        }
        double real() throws IOException {
            long low=uint32(),high=uint32();double value=Double.longBitsToDouble(low|(high<<32));
            if(!Double.isFinite(value))throw new IOException("Nonfinite XLSB number");return value;
        }
        String wide(int maximum) throws IOException {
            long length=uint32();
            if(length>maximum)throw new LimitReached();
            int count=Math.toIntExact(length*2);require(count);
            String value=StandardCharsets.UTF_16LE.newDecoder().onMalformedInput(CodingErrorAction.REPORT)
                .onUnmappableCharacter(CodingErrorAction.REPORT).decode(ByteBuffer.wrap(bytes,offset,count)).toString();
            offset+=count;
            if(value.indexOf(0)>=0 || value.indexOf(0xfffd)>=0 || value.indexOf(0xfffe)>=0)
                throw new IOException("Unconfirmed XLSB string");
            return value;
        }
        void skip(int length) throws IOException {require(length);offset+=length;}
        void end() throws IOException {if(remaining()!=0)throw new IOException("Unexpected BIFF12 value tail");}
    }
    static String rich(XlsbRecords.Values value) throws IOException {
        int flags=value.byteValue();
        if((flags&~3)!=0)throw new IOException("Invalid rich string flags");
        String text=value.wide(32767);
        // Phonetic auxiliary structures are not interpreted or mixed into the original text.
        if((flags&2)!=0)return null;
        if((flags&1)!=0) {
            long count=value.uint32();
            if(count>32767 || count>value.remaining()/4)throw new IOException("Invalid rich string runs");
            int previous=-1;
            for(int index=0;index<count;index++) {
                int start=value.uint16();value.uint16(); // Font index does not change stored text.
                if(start<=previous || start>=text.length() ||
                    start>0 && Character.isLowSurrogate(text.charAt(start)) && Character.isHighSurrogate(text.charAt(start-1)))
                    throw new IOException("Invalid rich string character range");
                previous=start;
            }
        }
        value.end();return text;
    }
    static String number(double value) throws IOException {
        if(!Double.isFinite(value))throw new IOException("Nonfinite XLSB number");
        return NumberToTextConverter.toText(value);
    }
    static double rk(long packed) throws IOException {
        if(packed<0 || packed>0xffffffffL)throw new IOException("Invalid RK value");
        double value=(packed&2)!=0 ? ((int)packed)>>2 : Double.longBitsToDouble((packed&0xfffffffcL)<<32);
        if((packed&1)!=0)value/=100.0;
        if(!Double.isFinite(value))throw new IOException("Nonfinite RK number");return value;
    }
    private XlsbRecords() {}
}
