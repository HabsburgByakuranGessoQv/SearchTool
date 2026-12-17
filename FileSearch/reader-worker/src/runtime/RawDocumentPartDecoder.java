import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.charset.*;
import java.util.Locale;
import java.util.regex.Pattern;

/** Decodes stored XML bytes without parsing markup, expanding entities or loading resources. */
final class RawDocumentPartDecoder {
    private static final Pattern DECLARATION=Pattern.compile("\\A<\\?xml\\s[^?]{0,1024}\\?>",Pattern.DOTALL);
    private static final Pattern ENCODING=Pattern.compile("\\bencoding\\s*=\\s*(['\"])([A-Za-z0-9._-]+)\\1");
    static String decode(byte[] bytes) throws IOException {
        int offset=0;String encoding="UTF-8";
        if(starts(bytes,0,0,0xfe,0xff)) {encoding="UTF-32BE";offset=4;}
        else if(starts(bytes,0xff,0xfe,0,0)) {encoding="UTF-32LE";offset=4;}
        else if(starts(bytes,0xef,0xbb,0xbf))offset=3;
        else if(starts(bytes,0xfe,0xff)) {encoding="UTF-16BE";offset=2;}
        else if(starts(bytes,0xff,0xfe)) {encoding="UTF-16LE";offset=2;}
        else if(starts(bytes,0,0,0,0x3c))encoding="UTF-32BE";
        else if(starts(bytes,0x3c,0,0,0))encoding="UTF-32LE";
        else if(starts(bytes,0,0x3c,0,0x3f))encoding="UTF-16BE";
        else if(starts(bytes,0x3c,0,0x3f,0))encoding="UTF-16LE";
        String text=Charset.forName(encoding).newDecoder().onMalformedInput(CodingErrorAction.REPORT)
            .onUnmappableCharacter(CodingErrorAction.REPORT).decode(ByteBuffer.wrap(bytes,offset,bytes.length-offset)).toString();
        var declaration=DECLARATION.matcher(text);
        if(declaration.find()) {
            var declared=ENCODING.matcher(declaration.group());
            if(declared.find()) {
                String name=declared.group(2).toUpperCase(Locale.ROOT).replace("_","-");
                boolean same=name.equals(encoding) || name.equals("UTF8") && encoding.equals("UTF-8") ||
                    name.equals("UTF-16") && encoding.startsWith("UTF-16") ||
                    name.equals("UTF-32") && encoding.startsWith("UTF-32");
                if(name.equals("US-ASCII") || name.equals("ASCII"))same=encoding.equals("UTF-8") && text.chars().allMatch(c->c<128);
                if(!same || declared.find())throw new IOException("Unsupported or conflicting part encoding");
            }
        }
        if(text.indexOf(0)>=0 || text.indexOf(0xfffd)>=0 || text.indexOf(0xfffe)>=0)
            throw new IOException("Unconfirmed raw part text");
        return text;
    }
    private static boolean starts(byte[] bytes,int... prefix) {
        if(bytes.length<prefix.length)return false;
        for(int index=0;index<prefix.length;index++)if((bytes[index]&255)!=prefix[index])return false;return true;
    }
    private RawDocumentPartDecoder() {}
}
