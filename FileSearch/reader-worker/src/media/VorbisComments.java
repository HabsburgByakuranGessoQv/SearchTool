import java.io.*;
import java.nio.*;
import java.nio.charset.*;
import java.util.*;

/** The stored Vorbis-comment block shared by FLAC, Vorbis and Opus, without decoding audio packets. */
final class VorbisComments {
    enum Ending { EXACT, VORBIS, OPUS_PADDING }
    record Field(String text,String label) {}
    record Result(List<Field> fields,boolean uncertain) {}
    static final class LimitReached extends IOException {}
    static Result read(byte[] source,Ending ending) throws Exception {
        if(source.length>1024*1024)throw new LimitReached();
        var input=ByteBuffer.wrap(source).order(ByteOrder.LITTLE_ENDIAN);
        var fields=new ArrayList<Field>();boolean uncertain=false;int characters=0;
        byte[] vendor=bytes(input);
        try {String text=text(vendor);if(!text.isEmpty()) {fields.add(new Field(text,"编码工具"));characters=text.length()+4;}}
        catch(CharacterCodingException | IllegalArgumentException invalid) {uncertain=true;}
        long count=number(input);if(count>8192)throw new LimitReached();
        for(int i=0;i<count;i++) {
            byte[] value=bytes(input);
            try {
                String entry=text(value);int separator=entry.indexOf('=');
                if(separator<1)throw new IllegalArgumentException("Missing field name");
                String name=entry.substring(0,separator);
                for(int p=0;p<name.length();p++)if(name.charAt(p)<0x20 || name.charAt(p)>0x7d || name.charAt(p)=='=')
                    throw new IllegalArgumentException("Invalid field name");
                if(name.length()>256)throw new IllegalArgumentException("Long field name");
                String content=entry.substring(separator+1),label=name.toUpperCase(Locale.ROOT)+" #"+(i+1);
                if(content.length()+label.length()>1000000-characters)throw new LimitReached();
                if(!content.isEmpty()) {fields.add(new Field(content,label));characters+=content.length()+label.length();}
            } catch(CharacterCodingException | IllegalArgumentException invalid) {uncertain=true;}
        }
        if(ending==Ending.VORBIS) {
            if(input.remaining()!=1 || input.get()!=1)throw new IOException("Invalid Vorbis framing bit");
        } else if(ending==Ending.OPUS_PADDING) {
            // Binary tail/padding is not a searchable comment. Do not guess its extension semantics.
            while(input.hasRemaining())if(input.get()!=0)uncertain=true;
        } else if(input.hasRemaining())throw new IOException("Trailing comment bytes");
        return new Result(List.copyOf(fields),uncertain);
    }
    private static long number(ByteBuffer input) throws IOException {
        if(input.remaining()<4)throw new EOFException();return Integer.toUnsignedLong(input.getInt());
    }
    private static byte[] bytes(ByteBuffer input) throws Exception {
        long length=number(input);if(length>input.remaining())throw new EOFException();
        if(length>65536) {input.position(input.position()+(int)length);return null;}
        var value=new byte[(int)length];input.get(value);return value;
    }
    private static String text(byte[] bytes) throws CharacterCodingException {
        if(bytes==null)throw new IllegalArgumentException("Large comment");
        String value=StandardCharsets.UTF_8.newDecoder().onMalformedInput(CodingErrorAction.REPORT)
            .onUnmappableCharacter(CodingErrorAction.REPORT).decode(ByteBuffer.wrap(bytes)).toString();
        if(value.indexOf('\0')>=0 || value.indexOf('\ufffd')>=0)throw new IllegalArgumentException("Unconfirmed text");
        return value;
    }
    private VorbisComments() {}
}

