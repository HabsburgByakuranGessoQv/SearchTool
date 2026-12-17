import java.io.*;
import java.nio.*;
import java.nio.charset.*;
import java.util.*;

/** Bounded stored audio tags only. No audio decoding, playback, external artwork or URL access. */
final class AudioTagExtractor {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    static final class LimitReached extends IOException {}
    private record Field(String text,String location) {}
    private static final long MAX_INPUT=64L*1024*1024;
    private static final int MAX_TAG=1024*1024,MAX_FIELDS=8192,MAX_FIELD=65536;
    private static boolean isAiff(String name) {
        return name.endsWith(".aif") || name.endsWith(".aiff");
    }

    static boolean supports(String name) {
        return name.endsWith(".mp3") || name.endsWith(".wav") || isAiff(name);
    }
    static boolean read(File source,Sink sink) throws Exception {
        var fields=new ArrayList<Field>();int[] characters={0};
        Sink collect=(kind,text,location)-> {
            if(fields.size()>=MAX_FIELDS || text.length()+location.length()>1000000-characters[0])throw new LimitReached();
            fields.add(new Field(text,location));characters[0]+=text.length()+location.length();
        };
        boolean complete;
        try(var input=new RandomAccessFile(source,"r")) {
            if(input.length()>MAX_INPUT)throw new LimitReached();
            String name = source.getName().toLowerCase(Locale.ROOT);
            if (isAiff(name)) complete = aiff(input, collect);
            else if (name.endsWith(".wav")) complete = wav(input, collect);
            else complete = mp3(input, collect);
        }
        // No field is published before container framing and declared audio-header checks finish.
        for(var field:fields)sink.emit("audioMetadata",field.text(),field.location());
        return complete;
    }
    private static boolean mp3(RandomAccessFile input,Sink sink) throws Exception {
        if(input.length()<4)throw new IOException("Missing MPEG header");
        byte[] first=new byte[3];input.readFully(first);input.seek(0);boolean complete=true;int fields=0;
        if(Arrays.equals(first,new byte[]{'I','D','3'})) {
            if(input.length()<14)throw new IOException("Incomplete ID3 header");
            var header=new byte[10];input.readFully(header);int version=header[3]&255;
            // Unsynchronisation, extended headers, compression/encryption and footers need their own proven framing.
            if((version!=3 && version!=4) || header[4]!=0 || header[5]!=0)throw new IOException("Unsupported ID3 version or flags");
            int size=synchsafe(header,6);if(size>MAX_TAG)throw new LimitReached();
            if(size>input.length()-14)throw new EOFException();
            var tag=new byte[size];input.readFully(tag);int offset=0;
            while(offset<tag.length) {
                boolean padding=true;for(int i=offset;i<tag.length && i<offset+10;i++)padding&=tag[i]==0;
                if(padding) {for(int i=offset;i<tag.length;i++)if(tag[i]!=0)throw new IOException("Invalid ID3 padding");break;}
                if(tag.length-offset<10)throw new IOException("Incomplete ID3 frame");
                for(int i=offset;i<offset+4;i++)if(!(tag[i]>='A' && tag[i]<='Z' || tag[i]>='0' && tag[i]<='9'))throw new IOException("Invalid ID3 frame id");
                String id=new String(tag,offset,4,StandardCharsets.US_ASCII);
                long length=version==4?synchsafe(tag,offset+4):Integer.toUnsignedLong(ByteBuffer.wrap(tag,offset+4,4).getInt());
                int flags=(tag[offset+8]&255)<<8 | tag[offset+9]&255;offset+=10;
                if(length>tag.length-offset)throw new IOException("Incomplete ID3 frame");
                if(++fields>MAX_FIELDS)throw new LimitReached();
                if(length>MAX_FIELD || flags!=0) {complete=false;offset+=(int)length;continue;}
                var value=Arrays.copyOfRange(tag,offset,offset+(int)length);offset+=(int)length;
                List<Field> parsed;
                try {parsed=frame(id,value,version,fields);}
                catch(CharacterCodingException | IllegalArgumentException malformed) {complete=false;continue;}
                if(parsed==null) {complete=false;continue;}
                // Output budget/cancellation failures belong to the caller and are not mistaken for malformed tags.
                for(var field:parsed)sink.emit("audioMetadata",field.text(),field.location());
            }
        }
        var audio=new byte[4];input.readFully(audio);
        if((audio[0]&255)!=255 || (audio[1]&0xe0)!=0xe0 || (audio[1]&0x18)==8 || (audio[1]&6)==0 ||
            (audio[2]&0xf0)==0 || (audio[2]&0xf0)==0xf0 || (audio[2]&12)==12 || (audio[3]&3)==2)
            throw new IOException("Missing supported MPEG header");
        if(input.length()>=128) {
            input.seek(input.length()-128);var v1=new byte[128];input.readFully(v1);
            if(v1[0]=='T' && v1[1]=='A' && v1[2]=='G') {
                int[] starts={3,33,63,93,97};int[] lengths={30,30,30,4,v1[125]==0 && v1[126]!=0?28:30};
                String[] names={"Title","Artist","Album","Year","Comment"};
                for(int i=0;i<starts.length;i++) {
                    String value=latin(v1,starts[i],lengths[i]);
                    if(!value.isEmpty())sink.emit("audioMetadata",value,"音频元数据 / ID3v1 / "+names[i]);
                }
                if(lengths[4]==28)sink.emit("audioMetadata",Integer.toString(v1[126]&255),"音频元数据 / ID3v1.1 / Track");
                // Genre number is a stored code, not an invented display name.
                sink.emit("audioMetadata",Integer.toString(v1[127]&255),"音频元数据 / ID3v1 / Genre code");
            }
        }
        return complete;
    }
    private static List<Field> frame(String id,byte[] bytes,int version,int index) throws CharacterCodingException {
        String location="音频元数据 / ID3v2."+version+" / "+id+" #"+index;
        if(id.startsWith("T") || id.equals("COMM") || id.equals("USLT")) {
            if(bytes.length<1)throw new IllegalArgumentException("Empty text frame");
            int start=1;
            if(id.equals("COMM") || id.equals("USLT")) {
                if(bytes.length<4)throw new IllegalArgumentException("Missing language");
                for(int i=1;i<4;i++)if(!(bytes[i]>='a' && bytes[i]<='z'))throw new IllegalArgumentException("Unknown language");
                location+=" / "+new String(bytes,1,3,StandardCharsets.US_ASCII);start=4;
            }
            String text=decode(bytes,start,bytes[0]&255,version);
            if(id.equals("TXXX") || id.equals("COMM") || id.equals("USLT")) {
                int separator=text.indexOf('\0');if(separator<0)throw new IllegalArgumentException("Missing description");
                String description=text.substring(0,separator);text=stripBom(text.substring(separator+1));
                location+=" / "+description;
            }
            text=stripEndZeros(text);
            if(version==3 && text.indexOf('\0')>=0)throw new IllegalArgumentException("Ambiguous v2.3 values");
            var result=new ArrayList<Field>();var values=text.split(String.valueOf((char)0),-1);
            if(values.length>256)throw new IllegalArgumentException("Too many values");
            for(int i=0;i<values.length;i++) {
                String value=stripBom(values[i]);if(value.isEmpty())continue;
                if(value.indexOf('\ufffd')>=0)throw new IllegalArgumentException("Unconfirmed characters");
                result.add(new Field(value,location+(values.length>1?" / 值 "+(i+1):"")));
            }
            return result;
        }
        return null;
    }
    private static String decode(byte[] bytes,int start,int encoding,int version) throws CharacterCodingException {
        Charset charset;
        if(encoding==0)charset=StandardCharsets.ISO_8859_1;
        else if(encoding==1) {
            if(bytes.length-start<2)throw new IllegalArgumentException("Missing UTF-16 BOM");
            if(bytes[start]==(byte)0xff && bytes[start+1]==(byte)0xfe)charset=StandardCharsets.UTF_16LE;
            else if(bytes[start]==(byte)0xfe && bytes[start+1]==(byte)0xff)charset=StandardCharsets.UTF_16BE;
            else throw new IllegalArgumentException("Missing UTF-16 BOM");
            start+=2;
        } else if(version==4 && encoding==2)charset=StandardCharsets.UTF_16BE;
        else if(version==4 && encoding==3)charset=StandardCharsets.UTF_8;
        else throw new IllegalArgumentException("Unsupported ID3 text encoding");
        return charset.newDecoder().onMalformedInput(CodingErrorAction.REPORT).onUnmappableCharacter(CodingErrorAction.REPORT)
            .decode(ByteBuffer.wrap(bytes,start,bytes.length-start)).toString();
    }
    private static String stripEndZeros(String value) {int n=value.length();while(n>0 && value.charAt(n-1)==0)n--;return value.substring(0,n);}
    private static String stripBom(String value) {return value.startsWith("\ufeff")?value.substring(1):value;}
    private static int synchsafe(byte[] value,int start) throws IOException {
        int result=0;for(int i=start;i<start+4;i++) {if((value[i]&128)!=0)throw new IOException("Invalid ID3 size");result=(result<<7)|(value[i]&127);}return result;
    }
    private static String latin(byte[] value,int start,int length) {
        int end=start+length;while(end>start && (value[end-1]==0 || value[end-1]==' '))end--;
        for(int i=start;i<end;i++)if(value[i]==0) {end=i;break;}
        return new String(value,start,end-start,StandardCharsets.ISO_8859_1);
    }
    private static boolean wav(RandomAccessFile input,Sink sink) throws Exception {
        if(input.length()<12 || !fourcc(input).equals("RIFF") || little(input)!=input.length()-8 || !fourcc(input).equals("WAVE"))
            throw new IOException("Unsupported RIFF WAVE");
        boolean format=false,data=false,complete=true;int chunks=0,fields=0;
        while(input.getFilePointer()<input.length()) {
            if(++chunks>10000)throw new LimitReached();
            if(input.length()-input.getFilePointer()<8)throw new EOFException();
            String name=fourcc(input);long size=little(input),start=input.getFilePointer(),end=start+size;
            if(size>input.length()-start || (size&1)>input.length()-end)throw new EOFException();
            if(name.equals("fmt ")) {
                if(format || size<16 || size>MAX_TAG)throw new IOException("Invalid WAVE format");
                format=true;var header=new byte[16];input.readFully(header);var b=ByteBuffer.wrap(header).order(ByteOrder.LITTLE_ENDIAN);
                int code=Short.toUnsignedInt(b.getShort()),channels=Short.toUnsignedInt(b.getShort());
                long rate=Integer.toUnsignedLong(b.getInt()),bytes=Integer.toUnsignedLong(b.getInt());
                int alignment=Short.toUnsignedInt(b.getShort()),bits=Short.toUnsignedInt(b.getShort());
                if(channels==0 || rate==0 || alignment==0)throw new IOException("Invalid WAVE parameters");
                String[] keys={"Format code","Channels","Samples per second","Bytes per second","Block alignment","Bits per sample"};
                long[] values={code,channels,rate,bytes,alignment,bits};
                for(int i=0;i<keys.length;i++)sink.emit("audioMetadata",Long.toString(values[i]),"音频元数据 / WAVE / "+keys[i]);
                if(code!=1 || size!=16)complete=false;
            } else if(name.equals("data")) {if(data)complete=false;data=true;}
            else if(name.equals("LIST")) {
                if(size<4)throw new IOException("Invalid WAVE list");
                if(fourcc(input).equals("INFO")) {
                    while(input.getFilePointer()<end) {
                        if(++fields>MAX_FIELDS)throw new LimitReached();
                        if(end-input.getFilePointer()<8)throw new EOFException();
                        String key=fourcc(input);long length=little(input);
                        if(length>end-input.getFilePointer() || (length&1)>end-input.getFilePointer()-length)throw new EOFException();
                        if(length>MAX_FIELD) {complete=false;input.seek(input.getFilePointer()+length);}
                        else {
                            var value=new byte[(int)length];input.readFully(value);
                            boolean ascii=true;for(byte c:value)ascii&=(c&128)==0;
                            if(!ascii)complete=false; // RIFF INFO has no reliable per-field charset declaration.
                            else {String text=latin(value,0,value.length);if(!text.isEmpty())sink.emit("audioMetadata",text,"音频元数据 / WAVE INFO / "+key+" #"+fields);}
                        }
                        if((length&1)!=0)input.readByte();
                    }
                } else complete=false;
            } else if(!name.equals("JUNK") && !name.equals("PAD "))complete=false;
            input.seek(end+(size&1));
        }
        if(!format || !data)throw new IOException("Missing WAVE audio structure");
        return complete;
    }
    private static boolean aiff(RandomAccessFile input, Sink sink) throws Exception {
        long length = input.length();
        if (length < 12 || !fourcc(input).equals("FORM") || Integer.toUnsignedLong(input.readInt()) != length - 8)
            throw new IOException("Invalid AIFF form");
        String type = fourcc(input);
        boolean compressedForm = type.equals("AIFC");
        if (!compressedForm && !type.equals("AIFF")) throw new IOException("Unsupported AIFF form type");

        var singleChunks = new HashSet<String>();
        long sampleFrames = -1, soundBytes = -1, frameBytes = 0;
        String codec = "NONE";
        boolean complete = true;
        for (int index = 1; input.getFilePointer() < length; index++) {
            if (index > 10000) throw new LimitReached();
            if (length - input.getFilePointer() < 8) throw new EOFException();
            String id = fourcc(input);
            long size = Integer.toUnsignedLong(input.readInt());
            long end = input.getFilePointer() + size;
            long next = end + (size & 1);
            if (next > length) throw new EOFException();
            switch (id) {
                case "COMM" -> {
                    if (!singleChunks.add(id) || (compressedForm ? size < 24 : size != 18))
                        throw new IOException("Invalid AIFF common chunk");
                    int channels = input.readShort();
                    sampleFrames = Integer.toUnsignedLong(input.readInt());
                    int bits = input.readShort();
                    int exponent = input.readUnsignedShort();
                    long significand = input.readLong();
                    if (channels <= 0 || bits < 1 || bits > 32 || exponent == 0 || exponent >= 0x7fff || significand >= 0)
                        throw new IOException("Invalid AIFF audio parameters");
                    frameBytes = channels * ((bits + 7L) / 8);
                    if (compressedForm) {
                        codec = fourcc(input);
                        int nameBytes = input.readUnsignedByte() + 1;
                        if (size != 22 + nameBytes + (nameBytes & 1))
                            throw new IOException("Invalid AIFC compression name");
                    }
                }
                case "FVER" -> {
                    if (!compressedForm || !singleChunks.add(id) || size != 4 || input.readInt() != 0xa2805140)
                        throw new IOException("Unsupported AIFC version");
                }
                case "SSND" -> {
                    if (!singleChunks.add(id) || size < 8) throw new IOException("Invalid AIFF sound chunk");
                    long offset = Integer.toUnsignedLong(input.readInt());
                    soundBytes = size - 8 - offset;
                    if (soundBytes < 0) throw new IOException("Invalid AIFF sound offset");
                }
                case "NAME", "AUTH", "(c) ", "ANNO" -> {
                    if (!id.equals("ANNO") && !singleChunks.add(id)) throw new IOException("Duplicate AIFF text chunk");
                    if (size > MAX_FIELD) complete = false;
                    else complete = aiffText(input, (int)size, id.stripTrailing() + " #" + index, sink) && complete;
                }
                case "COMT" -> {
                    if (!singleChunks.add(id)) throw new IOException("Duplicate AIFF comments chunk");
                    if (size > MAX_TAG) complete = false;
                    else complete = aiffComments(input, end, sink) && complete;
                }
                default -> complete = false;
            }
            if (next != end) {
                input.seek(end);
                if (input.readByte() != 0) throw new IOException("Invalid AIFF chunk padding");
            } else input.seek(next);
        }
        if (sampleFrames < 0 || (compressedForm && !singleChunks.contains("FVER")) ||
            (sampleFrames > 0 && (soundBytes <= 0 ||
                ((codec.equals("NONE") || codec.equals("sowt")) && soundBytes < sampleFrames * frameBytes))))
            throw new IOException("Incomplete AIFF audio structure");
        return complete;
    }

    private static boolean aiffComments(RandomAccessFile input, long end, Sink sink) throws Exception {
        if (end - input.getFilePointer() < 2) throw new EOFException();
        int count = input.readUnsignedShort();
        if (count > MAX_FIELDS) throw new LimitReached();
        boolean complete = true;
        for (int index = 1; index <= count; index++) {
            if (end - input.getFilePointer() < 8) throw new EOFException();
            input.readInt(); // Timestamp is not comment text.
            int marker = input.readShort();
            int size = input.readUnsignedShort();
            if (end - input.getFilePointer() < size + (size & 1)) throw new EOFException();
            String location = "COMT #" + index + (marker == 0 ? "" : " / Marker " + marker);
            complete = aiffText(input, size, location, sink) && complete;
            if ((size & 1) != 0) input.readByte();
        }
        if (input.getFilePointer() != end) throw new IOException("Invalid AIFF comments chunk");
        return complete;
    }

    private static boolean aiffText(RandomAccessFile input, int size, String location, Sink sink) throws Exception {
        byte[] bytes = new byte[size];
        input.readFully(bytes);
        for (byte value : bytes)
            if (value < 32 || value >= 127)
                if (value != '\t' && value != '\r' && value != '\n') return false;
        if (size > 0) sink.emit("audioMetadata", new String(bytes, StandardCharsets.US_ASCII), "音频元数据 / AIFF / " + location);
        return true;
    }

    private static String fourcc(RandomAccessFile input) throws IOException {
        byte[] bytes=new byte[4];input.readFully(bytes);
        for(byte value:bytes)if(value<32 || value>126)throw new IOException("Invalid audio chunk tag");
        return new String(bytes,StandardCharsets.US_ASCII);
    }
    private static long little(RandomAccessFile input) throws IOException {return Integer.toUnsignedLong(Integer.reverseBytes(input.readInt()));}
    private AudioTagExtractor() {}
}

