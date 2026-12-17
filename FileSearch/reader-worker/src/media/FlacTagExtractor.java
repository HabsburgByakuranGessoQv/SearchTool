import java.io.*;
import java.nio.*;
import java.util.*;

/** Native FLAC metadata blocks only, with no audio-frame decoding or cover extraction. */
final class FlacTagExtractor {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    static final class LimitReached extends IOException {}
    static boolean read(File source,Sink sink) throws Exception {
        var fields=new ArrayList<VorbisComments.Field>();boolean uncertain=false;
        try(var input=new RandomAccessFile(source,"r")) {
            if(input.length()>128L*1024*1024)throw new LimitReached();
            if(input.length()<42 || input.readInt()!=0x664c6143)throw new IOException("Missing native FLAC marker");
            boolean last=false,stream=false,comments=false;int blocks=0;long metadata=0;
            while(!last) {
                if(++blocks>1024)throw new LimitReached();
                if(input.length()-input.getFilePointer()<4)throw new EOFException();
                int header=input.readUnsignedByte(),type=header&127;last=(header&128)!=0;
                int length=(input.readUnsignedByte()<<16)|(input.readUnsignedByte()<<8)|input.readUnsignedByte();
                if(length>input.length()-input.getFilePointer())throw new EOFException();
                if(metadata+length>32L*1024*1024)throw new LimitReached();metadata+=length;
                if(!stream && type!=0 || type==127)throw new IOException("Invalid FLAC metadata order");
                long end=input.getFilePointer()+length;
                if(type==0) {
                    if(stream || length!=34)throw new IOException("Invalid STREAMINFO");stream=true;
                    var info=new byte[34];input.readFully(info);var b=ByteBuffer.wrap(info).order(ByteOrder.BIG_ENDIAN);
                    int minimum=Short.toUnsignedInt(b.getShort()),maximum=Short.toUnsignedInt(b.getShort());
                    long packed=ByteBuffer.wrap(info,10,8).getLong();
                    int rate=(int)(packed>>>44),channels=(int)((packed>>>41)&7)+1,bits=(int)((packed>>>36)&31)+1;
                    long samples=packed&0xfffffffffL;
                    if(minimum<16 || maximum<minimum || rate==0 || bits<4)throw new IOException("Invalid FLAC stream parameters");
                    fields.add(new VorbisComments.Field(Integer.toString(rate),"STREAMINFO / 采样率"));
                    fields.add(new VorbisComments.Field(Integer.toString(channels),"STREAMINFO / 声道"));
                    fields.add(new VorbisComments.Field(Integer.toString(bits),"STREAMINFO / 位深"));
                    if(samples!=0)fields.add(new VorbisComments.Field(Long.toString(samples),"STREAMINFO / 声明采样数"));
                } else if(type==4) {
                    if(comments)throw new IOException("Ambiguous comment block");comments=true;
                    if(length>1024*1024)throw new LimitReached();
                    var bytes=new byte[length];input.readFully(bytes);
                    var parsed=VorbisComments.read(bytes,VorbisComments.Ending.EXACT);uncertain|=parsed.uncertain();
                    for(var field:parsed.fields())fields.add(new VorbisComments.Field(field.text(),"VORBIS_COMMENT / "+field.label()));
                } else if(type!=1 && type!=3)uncertain=true;
                input.seek(end);
            }
            // Only confirm that audio framing begins here, never report a verified audio MD5 or decoded samples.
            if(input.length()-input.getFilePointer()<2 || input.readUnsignedByte()!=255 || (input.readUnsignedByte()&0xfe)!=0xf8)
                throw new IOException("Missing FLAC frame marker");
        }
        for(var field:fields)sink.emit("flacMetadata",field.text(),"音频元数据 / FLAC / "+field.label());
        return !uncertain;
    }
    private FlacTagExtractor() {}
}

