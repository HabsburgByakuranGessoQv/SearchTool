import java.io.*;
import java.nio.*;
import java.nio.charset.StandardCharsets;
import java.util.*;

/** Single logical Ogg Vorbis, Opus or Speex stream with checked page integrity. */
final class OggTagExtractor {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    static final class LimitReached extends IOException {}
    private static final int[] CRC_TABLE = crcTable();
    private final List<VorbisComments.Field> fields=new ArrayList<>();
    private final String expectedCodec;
    private String codec;
    private int requiredHeaders=3,packets;
    private boolean uncertain,audio;
    static boolean supports(String name) {
        return name.endsWith(".ogg") || name.endsWith(".opus") || name.endsWith(".spx");
    }
    static boolean read(File source,Sink sink) throws Exception {
        if(source.length()>128L*1024*1024)throw new LimitReached();
        String name = source.getName().toLowerCase(Locale.ROOT);
        String expected = name.endsWith(".opus") ? "Opus" : name.endsWith(".spx") ? "Speex" : null;
        var reader = new OggTagExtractor(expected);
        reader.pages(source);
        for(var field:reader.fields)sink.emit("oggMetadata",field.text(),"音频元数据 / OGG "+reader.codec+" / "+field.label());
        return !reader.uncertain;
    }
    private void pages(File source) throws Exception {
        try(var input=new DataInputStream(new BufferedInputStream(new FileInputStream(source),65536))) {
            long serial=-1,sequence=0,bytes=0;int pages=0,packetBytes=0;boolean pending=false,ended=false;
            var packet=new ByteArrayOutputStream();
            while(!ended) {
                if(++pages>100000)throw new LimitReached();
                var header=new byte[27];input.readFully(header);
                if(header[0]!='O' || header[1]!='g' || header[2]!='g' || header[3]!='S' || header[4]!=0)throw new IOException("Invalid Ogg page");
                int flags=header[5]&255;if((flags&~7)!=0 || (((flags&1)!=0)!=pending))throw new IOException("Invalid Ogg continuation");
                var numbers=ByteBuffer.wrap(header).order(ByteOrder.LITTLE_ENDIAN);
                long currentSerial=Integer.toUnsignedLong(numbers.getInt(14)),currentSequence=Integer.toUnsignedLong(numbers.getInt(18));
                if(pages==1) {
                    if((flags&2)==0 || currentSequence!=0)throw new IOException("Missing Ogg beginning");serial=currentSerial;
                } else if((flags&2)!=0 || currentSerial!=serial)throw new IOException("Unsupported chained or multiplexed Ogg");
                if(currentSequence!=sequence++)throw new IOException("Ogg sequence changed");
                long expected=Integer.toUnsignedLong(numbers.getInt(22));Arrays.fill(header,22,26,(byte)0);
                int segments=header[26]&255;var lacing=new byte[segments];input.readFully(lacing);int size=0;
                for(byte lace:lacing)size+=lace&255;bytes+=27L+segments+size;
                if(bytes>128L*1024*1024)throw new LimitReached();
                var body=new byte[size];input.readFully(body);
                int crc=crc(0,header);crc=crc(crc,lacing);crc=crc(crc,body);
                if(Integer.toUnsignedLong(crc)!=expected)throw new IOException("Ogg checksum mismatch");
                int offset=0;
                for(byte lace:lacing) {
                    int count=lace&255;packetBytes+=count;if(packetBytes>1024*1024)throw new LimitReached();
                    if(packets<requiredHeaders)packet.write(body,offset,count);
                    offset+=count;pending=count==255;
                    if(!pending) {
                        if(packets>=1000000)throw new LimitReached();
                        if(packets<requiredHeaders)header(packet.toByteArray(),packets);
                        else {
                            if(packetBytes==0)throw new IOException("Empty Ogg audio packet");audio=true;
                        }
                        packets++;packet.reset();packetBytes=0;
                    }
                }
                if(pages==1 && (packets!=1 || pending))throw new IOException("Identification must occupy the first page");
                ended=(flags&4)!=0;
                if(ended && (pending || packets<requiredHeaders || !audio || input.read()!=-1))
                    throw new IOException("Incomplete or chained Ogg end");
            }
        }
    }
    private void header(byte[] value,int index) throws Exception {
        if(index==0) {
            if(starts(value,new byte[]{1,'v','o','r','b','i','s'})) {
                if(value.length!=30)throw new IOException("Invalid Vorbis identification");
                var b=ByteBuffer.wrap(value).order(ByteOrder.LITTLE_ENDIAN);
                int channels=value[11]&255,small=value[28]&15,large=(value[28]&255)>>>4;
                long rate=Integer.toUnsignedLong(b.getInt(12));
                if(b.getInt(7)!=0 || channels==0 || rate==0 || small<6 || large>13 || small>large || value[29]!=1)
                    throw new IOException("Unsupported Vorbis identification");
                codec="Vorbis";
                fields.add(new VorbisComments.Field(Integer.toString(channels),"识别头 / 声道"));
                fields.add(new VorbisComments.Field(Long.toString(rate),"识别头 / 采样率"));
            } else if(starts(value,"OpusHead".getBytes(StandardCharsets.US_ASCII))) {
                if(value.length<19 || value[8]!=1)throw new IOException("Unsupported Opus version");
                int channels=value[9]&255,mapping=value[18]&255;
                if(channels==0)throw new IOException("Invalid Opus channels");
                if(mapping==0) {if(value.length!=19 || channels>2)throw new IOException("Invalid Opus mapping");}
                else if(mapping==1) {
                    if(channels>8 || value.length!=21+channels)throw new IOException("Invalid Opus mapping");
                    int streams=value[19]&255,coupled=value[20]&255;
                    if(streams==0 || coupled>streams || streams+coupled>255)throw new IOException("Invalid Opus streams");
                    for(int i=21;i<value.length;i++)if((value[i]&255)!=255 && (value[i]&255)>=streams+coupled)
                        throw new IOException("Invalid Opus channel index");
                } else throw new IOException("Unsupported Opus mapping family");
                codec="Opus";requiredHeaders=2;
                var b=ByteBuffer.wrap(value).order(ByteOrder.LITTLE_ENDIAN);long rate=Integer.toUnsignedLong(b.getInt(12));
                fields.add(new VorbisComments.Field(Integer.toString(channels),"识别头 / 声道"));
                if(rate!=0)fields.add(new VorbisComments.Field(Long.toString(rate),"识别头 / 声明原采样率"));
            } else if (starts(value, "Speex   ".getBytes(StandardCharsets.US_ASCII))) {
                speexHeader(value);
            } else throw new IOException("Unsupported Ogg codec");
            if (expectedCodec != null && !expectedCodec.equals(codec)) throw new IOException("Ogg codec does not match suffix");
        } else if(index==1) {
            byte[] prefix = switch (codec) {
                case "Vorbis" -> new byte[]{3,'v','o','r','b','i','s'};
                case "Opus" -> "OpusTags".getBytes(StandardCharsets.US_ASCII);
                default -> new byte[0]; // Speex starts directly with the Vorbis-comment payload.
            };
            if(!starts(value,prefix))throw new IOException("Missing Ogg comments");
            var ending = switch (codec) {
                case "Vorbis" -> VorbisComments.Ending.VORBIS;
                case "Opus" -> VorbisComments.Ending.OPUS_PADDING;
                default -> VorbisComments.Ending.EXACT;
            };
            var comments=VorbisComments.read(Arrays.copyOfRange(value,prefix.length,value.length), ending);
            uncertain|=comments.uncertain();
            for(var field:comments.fields())fields.add(new VorbisComments.Field(field.text(),"评论 / "+field.label()));
        } else if(codec.equals("Vorbis") && (!starts(value,new byte[]{5,'v','o','r','b','i','s'}) || value.length<8))
            throw new IOException("Missing Vorbis setup header");
        // Setup codebooks and audio packet semantics are deliberately not interpreted.
    }
    private void speexHeader(byte[] value) throws IOException {
        if (value.length != 80) throw new IOException("Invalid Speex identification length");
        var header = ByteBuffer.wrap(value).order(ByteOrder.LITTLE_ENDIAN);
        int rate = header.getInt(36), mode = header.getInt(40), channels = header.getInt(48);
        int vbr = header.getInt(60), frames = header.getInt(64), extra = header.getInt(68);
        if (header.getInt(28) != 1 || header.getInt(32) != value.length || rate <= 0 || mode < 0 || mode > 2 ||
            header.getInt(44) < 0 || channels < 1 || channels > 2 || header.getInt(56) <= 0 ||
            (vbr != 0 && vbr != 1) || frames <= 0 || extra < 0 || header.getInt(72) != 0 || header.getInt(76) != 0)
            throw new IOException("Unsupported Speex identification");
        if (extra > 8192) throw new LimitReached();
        codec = "Speex";
        requiredHeaders = 2 + extra;
        uncertain = extra != 0;
        fields.add(new VorbisComments.Field(Integer.toString(channels),"识别头 / 声道"));
        fields.add(new VorbisComments.Field(Integer.toString(rate),"识别头 / 采样率"));
    }
    private static boolean starts(byte[] value,byte[] prefix) {
        if(value.length<prefix.length)return false;
        for(int i=0;i<prefix.length;i++)if(value[i]!=prefix[i])return false;return true;
    }
    private static int[] crcTable() {
        var table = new int[256];
        for (int value = 0; value < table.length; value++) {
            int crc = value << 24;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc << 1) ^ (crc < 0 ? 0x04c11db7 : 0);
            table[value] = crc;
        }
        return table;
    }
    private static int crc(int crc,byte[] bytes) {
        for (byte value : bytes)
            crc = (crc << 8) ^ CRC_TABLE[(crc >>> 24) ^ (value & 255)];
        return crc;
    }
    private OggTagExtractor(String expectedCodec) {
        this.expectedCodec = expectedCodec;
    }
}

