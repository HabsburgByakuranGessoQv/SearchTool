import java.io.IOException;
import java.math.BigDecimal;
import java.math.RoundingMode;
import java.nio.*;
import java.nio.charset.*;
import java.util.*;

/** Strict bounded PAX records and GNU long names; layout-changing sparse metadata is unsupported. */
final class TarExtendedHeaders {
    static Map<String,String> pax(byte[] data) throws IOException {
        if(data.length>1048576)throw invalid();
        var result=new LinkedHashMap<String,String>();int offset=0;
        while(offset<data.length) {
            int space=offset;long length=0;
            while(space<data.length && data[space]!=' ') {
                int digit=data[space]-'0';
                if(digit<0 || digit>9 || space-offset>=7)throw invalid();
                length=length*10+digit;space++;
            }
            if(space==offset || space>=data.length || length<=space-offset+3 || length>data.length-offset)throw invalid();
            int end=offset+(int)length;
            if(data[end-1]!='\n')throw invalid();
            int equals=space+1;while(equals<end-1 && data[equals]!='=')equals++;
            if(equals==space+1 || equals>=end-1)throw invalid();
            var key=utf8(data,space+1,equals-space-1);
            var value=utf8(data,equals+1,end-equals-2);
            if(key.length()>256 || key.indexOf('\0')>=0 || value.indexOf('\0')>=0 || result.putIfAbsent(key,value)!=null || result.size()>1024)throw invalid();
            if(key.startsWith("GNU.sparse.") || key.equals("SCHILY.realsize") ||
                key.equals("SCHILY.filetype") && value.equals("sparse") || key.equals("hdrcharset") && !value.isEmpty() && !value.equals("UTF-8"))
                throw invalid();
            offset=end;
        }
        return result;
    }
    static String longName(byte[] data) throws IOException {
        if(data.length==0 || data.length>32769)throw invalid();
        int length=0;while(length<data.length && data[length]!=0)length++;
        for(int i=length;i<data.length;i++)if(data[i]!=0)throw invalid();
        var value=utf8(data,0,length);
        if(value.isEmpty() || value.length()>32767)throw invalid();
        return value;
    }
    static String path(Map<String,String> values,String fallback) throws IOException {
        var value=values.getOrDefault("path",fallback);
        if(value.isEmpty() || value.length()>32767 || value.indexOf('\0')>=0)throw invalid();
        return value;
    }
    static long size(Map<String,String> values,long fallback) throws IOException {
        var raw=values.get("size");if(raw==null)return fallback;
        if(raw.isEmpty() || raw.length()>20 || !raw.matches("[0-9]+"))throw invalid();
        try {return Long.parseLong(raw);}catch(NumberFormatException invalid) {throw invalid();}
    }
    static Long modified(Map<String,String> values,Long fallback) {
        var raw=values.get("mtime");if(raw==null)return fallback;
        if(raw.length()>80 || !raw.matches("-?[0-9]+(\\.[0-9]+)?"))return null;
        try {
            long millis=new BigDecimal(raw).movePointRight(3).setScale(0,RoundingMode.FLOOR).longValueExact();
            return millis>=-62135596800000L && millis<=253402300799999L?millis:null;
        } catch(ArithmeticException invalid) {return null;}
    }
    static Map<String,String> apply(Map<String,String> inherited,Map<String,String> updates) throws IOException {
        var values=new LinkedHashMap<>(inherited);
        for(var entry:updates.entrySet()) {
            if(entry.getValue().isEmpty())values.remove(entry.getKey());
            else values.put(entry.getKey(),entry.getValue());
            if(values.size()>1024)throw invalid();
        }
        return values;
    }
    private static String utf8(byte[] data,int offset,int length) throws IOException {
        try {return StandardCharsets.UTF_8.newDecoder().onMalformedInput(CodingErrorAction.REPORT).onUnmappableCharacter(CodingErrorAction.REPORT)
            .decode(ByteBuffer.wrap(data,offset,length)).toString();}
        catch(CharacterCodingException invalid) {throw invalid();}
    }
    private static IOException invalid() {return new IOException("ArchiveReadFailed");}
    private TarExtendedHeaders() {}
}

