import java.io.*;
import java.util.Arrays;
import java.util.zip.CRC32;

/** Strict physical framing before a tolerant library can salvage an incomplete inventory. */
final class RarArchiveStructure {
    private static final byte[] FOUR={0x52,0x61,0x72,0x21,0x1a,0x07,0x00};
    private static final byte[] FIVE={0x52,0x61,0x72,0x21,0x1a,0x07,0x01,0x00};
    static void verify(RandomAccessFile source) throws IOException {
        source.seek(0);byte[] signature=new byte[8];int got=source.read(signature);
        if(got>=8 && Arrays.equals(signature,FIVE))scan(source,true,8);
        else if(got>=7 && Arrays.equals(Arrays.copyOf(signature,7),FOUR))scan(source,false,7);
        else throw new IOException("ArchiveReadFailed");
    }
    private static void scan(RandomAccessFile source,boolean five,long at) throws IOException {
        int blocks=0;long metadata=0;boolean main=false;
        while(at<source.length()) {
            if(++blocks>100000)throw new IOException("ContentLimitReached");
            source.seek(at);long size,data=0;boolean end=false;
            if(five) {
                long expected=Integer.toUnsignedLong(Integer.reverseBytes(source.readInt()));
                var prefix=new ByteArrayOutputStream();long headerSize=number(source,prefix);
                if(headerSize<2 || headerSize>1024*1024)throw new IOException("CorruptMember");
                byte[] body=new byte[(int)headerSize];source.readFully(body);
                var crc=new CRC32();crc.update(prefix.toByteArray());crc.update(body);
                if(crc.getValue()!=expected)throw new IOException("CorruptMember");
                size=4+prefix.size()+headerSize;var input=new ByteArrayInputStream(body);
                long type=number(input),flags=number(input),extra=(flags&1)!=0?number(input):0;
                if((flags&2)!=0)data=number(input);
                if((flags&24)!=0)throw new IOException("UnsupportedMember");
                if(extra>input.available())throw new IOException("CorruptMember");
                if(type==1) {
                    if(main || (number(input)&1)!=0)throw new IOException("UnsupportedMember");
                    main=true;
                } else if(type==4)throw new IOException("PasswordRequired");
                else if(type==5) {
                    if((number(input)&1)!=0 || data!=0)throw new IOException("UnsupportedMember");
                    end=true;
                } else if(type!=2 && type!=3)throw new IOException("UnsupportedMember");
            } else {
                byte[] base=new byte[7];source.readFully(base);int flags=u16(base,3);size=u16(base,5);
                if(size<7)throw new IOException("CorruptMember");
                byte[] header=new byte[(int)size];System.arraycopy(base,0,header,0,7);source.readFully(header,7,header.length-7);
                var crc=new CRC32();crc.update(header,2,header.length-2);
                if((crc.getValue()&0xffff)!=u16(header,0))throw new IOException("CorruptMember");
                int type=header[2]&255;
                if((flags&0x8000)!=0) {if(size<11)throw new IOException("CorruptMember");data=u32(header,7);}
                if(type==0x73) {
                    if(main || size<13 || (flags&1)!=0)throw new IOException("UnsupportedMember");
                    if((flags&0x80)!=0)throw new IOException("PasswordRequired");main=true;
                } else if(type==0x74) {
                    if(size<32 || (flags&3)!=0)throw new IOException("UnsupportedMember");
                    if((flags&4)!=0)throw new IOException("PasswordRequired");
                    data=u32(header,7);
                    if((flags&0x100)!=0) {
                        if(size<40 || u32(header,32)!=0)throw new IOException("ContentLimitReached");
                    }
                } else if(type==0x7b) {
                    if((flags&1)!=0 || data!=0)throw new IOException("UnsupportedMember");end=true;
                } else if(type<0x75 || type>0x7a)throw new IOException("UnsupportedMember");
            }
            if(size>16*1024*1024-metadata)throw new IOException("ContentLimitReached");metadata+=size;
            if(!main || data<0 || size>source.length()-at || data>source.length()-at-size)throw new IOException("CorruptMember");
            at+=size+data;
            if(end) {if(at!=source.length())throw new IOException("CorruptMember");return;}
        }
        throw new IOException("CorruptMember"); // Missing end marker is never a complete inventory.
    }
    private static long number(RandomAccessFile input,ByteArrayOutputStream raw) throws IOException {
        long value=0;
        for(int shift=0;shift<63;shift+=7) {int part=input.readUnsignedByte();raw.write(part);value|=(long)(part&127)<<shift;if((part&128)==0)return value;}
        throw new IOException("CorruptMember");
    }
    private static long number(InputStream input) throws IOException {
        long value=0;
        for(int shift=0;shift<63;shift+=7) {int part=input.read();if(part<0)throw new EOFException();value|=(long)(part&127)<<shift;if((part&128)==0)return value;}
        throw new IOException("CorruptMember");
    }
    private static int u16(byte[] value,int at) {return (value[at]&255)|((value[at+1]&255)<<8);}
    private static long u32(byte[] value,int at) {return Integer.toUnsignedLong((value[at]&255)|((value[at+1]&255)<<8)|((value[at+2]&255)<<16)|((value[at+3]&255)<<24));}
    private RarArchiveStructure() {}
}
