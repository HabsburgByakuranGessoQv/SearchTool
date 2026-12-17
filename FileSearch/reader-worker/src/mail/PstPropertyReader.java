package com.pff;

import java.io.IOException;
import java.io.UnsupportedEncodingException;
import org.apache.poi.util.CodePageUtil;
import java.nio.*;
import java.nio.charset.*;

/** Narrow, read-only adapter for the pinned java-libpst 0.9.3 property representation.
 * Avoids vendor string getters that swallow external-value failures or guess the JVM charset. */
public final class PstPropertyReader {
    public record Text(String value,boolean confirmed) {}
    public record AttachmentStream(java.io.InputStream stream,long size) implements AutoCloseable {
        public void close() throws IOException {stream.close();}
    }
    public static long attachmentSize(PSTAttachment source) throws IOException,PSTException {
        if(source==null)throw new IllegalArgumentException("Missing attachment");
        var method=source.items.get(0x3705);
        if(method==null || method.entryValueType!=3 || method.entryValueReference!=1)
            throw new IOException("Only stored attachment bytes are supported");
        var data=source.items.get(0x3701);
        if(data==null || data.entryValueType!=258)throw new IOException("Missing binary attachment data");
        long size=source.getFilesize();
        if(size<0 || size>128L*1024*1024)throw new IOException("Attachment size limit");
        return size;
    }
    public static AttachmentStream openAttachment(PSTAttachment source) throws IOException,PSTException {
        long size=attachmentSize(source);
        return new AttachmentStream(source.getFileInputStream(),size);
    }
    public record Binary(byte[] value,boolean confirmed) {}
    public static Binary readCompressedRtf(PSTMessage source) throws IOException,PSTException {
        if(source==null)throw new IllegalArgumentException("Missing RTF source");
        var item=source.items.get(0x1009);
        if(item==null)return new Binary(new byte[0],true);
        if(item.entryValueType!=258)return new Binary(new byte[0],false);
        var value=readBytes(source,item,2*1024*1024);
        return value==null?new Binary(new byte[0],false):new Binary(value,true);
    }

    public static Text read(PSTObject source,int property,int maximumBytes) throws IOException,PSTException {
        if(source==null || maximumBytes<1 || maximumBytes>2*1024*1024)throw new IllegalArgumentException("Invalid property request");
        var item=source.items.get(property);
        if(item==null)return new Text("",true);
        if(item.entryValueType!=31 && item.entryValueType!=30)return new Text("",false);
        var value=readBytes(source,item,maximumBytes);
        return value==null?new Text("",false):decode(value,item.entryValueType);
    }
    public static Text readHtml(PSTMessage source,int maximumBytes) throws IOException,PSTException {
        if(source==null || maximumBytes<1 || maximumBytes>2*1024*1024)throw new IllegalArgumentException("Invalid HTML request");
        var item=source.items.get(0x1013);
        if(item==null)return new Text("",true);
        if(item.entryValueType!=31 && item.entryValueType!=30 && item.entryValueType!=258)return new Text("",false);
        var value=readBytes(source,item,maximumBytes);
        if(value==null)return new Text("",false);
        if(item.entryValueType==31)return decode(value,31);
        Integer codepage=integer(source,0x3fde);
        if(codepage==null)codepage=integer(source,0x3ffd);
        return decodeHtml(value,codepage);
    }
    private static Integer integer(PSTObject source,int property) throws IOException {
        return codepage(source.items.get(property));
    }
    static Integer codepage(PSTTableBCItem item) throws IOException {
        if(item==null)return null;
        // The pinned table parser marks inline 32-bit values as external references too.
        if(item.entryValueType!=3 || item.entryValueReference<=0)
            throw new IOException("Unconfirmed HTML codepage");
        return item.entryValueReference;
    }
    private static byte[] readBytes(PSTObject source,PSTTableBCItem item,int maximumBytes) throws IOException,PSTException {
        byte[] value;
        if(item.isExternalValueReference) {
            if(source.localDescriptorItems==null)throw new IOException("Missing property descriptor");
            var descriptor=source.localDescriptorItems.get(item.entryValueReference);
            if(descriptor==null)throw new IOException("Missing property descriptor");
            int size=descriptor.getDataSize();
            if(size<0)throw new IOException("Invalid property size");
            if(size>maximumBytes)return null;
            value=descriptor.getData();
            if(value==null || value.length!=size)throw new IOException("Incomplete property");
        } else value=item.data;
        return value==null || value.length>maximumBytes?null:value;
    }
    public static Text readContactNamed(PSTContact source,int identifier,int maximumBytes) throws IOException,PSTException {
        if(source==null || maximumBytes<1 || maximumBytes>2*1024*1024 || identifier<0x8080 || identifier>0x80a4)throw new IllegalArgumentException("Invalid contact property");
        int offset=identifier&15;
        if(offset!=0 && offset!=2 && offset!=3 && offset!=4)throw new IllegalArgumentException("Unknown contact property");
        int property=source.pstFile.getNameToIdMapItem(identifier,PSTFile.PSETID_Address);
        if(property==-1)return new Text("",true);
        if(property<0x8000 || property>0xffff)throw new IOException("Invalid named property mapping");
        return read(source,property,maximumBytes);
    }
    static Text decode(byte[] bytes,int type) {
        try {
            String text;
            if(type==31)text=StandardCharsets.UTF_16LE.newDecoder().onMalformedInput(CodingErrorAction.REPORT)
                .onUnmappableCharacter(CodingErrorAction.REPORT).decode(ByteBuffer.wrap(bytes)).toString();
            else if(type==30) {
                // String8 without a verified code-page contract is confirmed only for ASCII bytes.
                for(byte value:bytes)if((value&128)!=0)return new Text("",false);
                text=StandardCharsets.US_ASCII.decode(ByteBuffer.wrap(bytes)).toString();
            } else return new Text("",false);
            return cleaned(text);
        } catch(CharacterCodingException invalid) {return new Text("",false);}
    }
    static Text decodeHtml(byte[] bytes,Integer codepage) {
        try {
            Charset charset=codepage==null?StandardCharsets.US_ASCII:
                Charset.forName(CodePageUtil.codepageToEncoding(codepage,true));
            // A contradictory BOM is not decoded as ordinary text under a different code page.
            if(bytes.length>=3 && bytes[0]==(byte)0xef && bytes[1]==(byte)0xbb && bytes[2]==(byte)0xbf &&
                !charset.equals(StandardCharsets.UTF_8))return new Text("",false);
            if(bytes.length>=2 && bytes[0]==(byte)0xff && bytes[1]==(byte)0xfe &&
                !charset.equals(StandardCharsets.UTF_16LE))return new Text("",false);
            if(bytes.length>=2 && bytes[0]==(byte)0xfe && bytes[1]==(byte)0xff &&
                !charset.equals(StandardCharsets.UTF_16BE))return new Text("",false);
            return cleaned(charset.newDecoder().onMalformedInput(CodingErrorAction.REPORT)
                .onUnmappableCharacter(CodingErrorAction.REPORT).decode(ByteBuffer.wrap(bytes)).toString());
        } catch(UnsupportedEncodingException | IllegalArgumentException | CharacterCodingException invalid) {
            return new Text("",false);
        }
    }
    private static Text cleaned(String text) {
        int end=text.length();while(end>0 && text.charAt(end-1)==0)end--;
        if(end!=text.length())text=text.substring(0,end);
        if(text.startsWith("\ufeff"))text=text.substring(1);
        if(text.indexOf('\0')>=0 || text.indexOf('\ufffd')>=0 || text.indexOf('\ufffe')>=0)return new Text("",false);
        return new Text(text,true);
    }
    private PstPropertyReader() {}
}

