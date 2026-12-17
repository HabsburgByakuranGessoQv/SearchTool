import java.io.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import java.util.zip.*;
import com.drew.imaging.*;
import com.drew.lang.KeyValuePair;
import com.drew.lang.Rational;
import com.drew.metadata.*;

/** Metadata only: never decodes pixels, executes profiles, or follows embedded links. */
final class ImageMetadataExtractor {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    static final class LimitReached extends IOException {}
    private static final long MAX_INPUT=32L*1024*1024;
    private static final int MAX_FIELD=65536,MAX_DIRECTORIES=1024,MAX_TAGS=8192,MAX_CHUNK=1024*1024;
    static boolean supports(String name) {
        return name.endsWith(".jpg") || name.endsWith(".jpeg") || name.endsWith(".png") ||
            name.endsWith(".tif") || name.endsWith(".tiff") || name.endsWith(".gif") || name.endsWith(".bmp");
    }
    static boolean read(File source,Sink sink) throws Exception {
        long length=source.length();if(length>MAX_INPUT)throw new LimitReached();
        String name=source.getName().toLowerCase(Locale.ROOT);
        FileType expected=name.endsWith(".png")?FileType.Png:name.endsWith(".gif")?FileType.Gif:name.endsWith(".bmp")?FileType.Bmp:name.endsWith(".tif") || name.endsWith(".tiff")?FileType.Tiff:FileType.Jpeg;
        Metadata metadata;
        try(var input=new BufferedInputStream(new FileInputStream(source),65536)) {
            if(FileTypeDetector.detectFileType(input)!=expected)throw new IOException("Image type mismatch");
            if(expected==FileType.Png)validatePng(source);
            // Stream overload deliberately excludes the staged file's invented name and filesystem timestamps.
            metadata=ImageMetadataReader.readMetadata(input,length,expected);
        }
        if(metadata.getDirectoryCount()>MAX_DIRECTORIES)throw new LimitReached();
        boolean complete=!metadata.hasErrors();int directoryIndex=0,tags=0;
        var xmpBudget=new XmpMetadataFields.Budget();
        for(var directory:metadata.getDirectories()) {
            directoryIndex++;
            if(directory instanceof com.drew.metadata.xmp.XmpDirectory xmp) {
                complete=XmpMetadataFields.read(xmp,directoryIndex,xmpBudget,sink) && complete;continue;
            }
            if(directory.hasErrors()) {complete=false;continue;}
            String group=clean(directory.getName());if(group==null) {complete=false;continue;}
            for(var tag:directory.getTags()) {
                if(++tags>MAX_TAGS)throw new LimitReached();
                String label=clean(tag.getTagName());
                if(!tag.hasTagName() || label==null) {complete=false;continue;}
                String location="图像元数据 / "+group+" #"+directoryIndex+" / "+label;
                Object value=directory.getObject(tag.getTagType());
                if(value instanceof List<?> values) {
                    if(values.size()>256)throw new LimitReached();
                    int part=0;
                    for(var entry:values) {
                        part++;
                        if(!(entry instanceof KeyValuePair pair)) {complete=false;continue;}
                        if(directory instanceof com.drew.metadata.png.PngDirectory && "XML:com.adobe.xmp".equals(pair.getKey()))continue;
                        String key=clean(pair.getKey()),text=string(pair.getValue());
                        if(key==null || text==null) {complete=false;continue;}
                        sink.emit("imageMetadata",text,location+" / "+key+" #"+part);
                    }
                } else if(value instanceof String[] values) {
                    if(values.length>256)throw new LimitReached();
                    for(int i=0;i<values.length;i++) {
                        String text=clean(values[i]);if(text==null) {complete=false;continue;}
                        sink.emit("imageMetadata",text,location+" #"+(i+1));
                    }
                } else if(value instanceof StringValue[] values) {
                    if(values.length>256)throw new LimitReached();
                    for(int i=0;i<values.length;i++) {
                        String text=string(values[i]);if(text==null) {complete=false;continue;}
                        sink.emit("imageMetadata",text,location+" #"+(i+1));
                    }
                } else {
                    String text=value instanceof String s?clean(s):value instanceof StringValue s?string(s):
                        value instanceof Number || value instanceof Boolean || value instanceof Rational?clean(directory.getDescription(tag.getTagType())):null;
                    if(text==null) {complete=false;continue;}
                    sink.emit("imageMetadata",text,location);
                }
            }
        }
        return complete;
    }
    private static String string(StringValue value) {
        if(value==null || value.getBytes().length>MAX_FIELD)return null;
        return clean(value.toString());
    }
    private static String clean(String text) {
        if(text==null || text.length()>MAX_FIELD || text.indexOf('\0')>=0 || text.indexOf('\ufffd')>=0)return null;
        for(int i=0;i<text.length();i++) {
            char c=text.charAt(i);
            if(Character.isHighSurrogate(c)) {if(++i>=text.length() || !Character.isLowSurrogate(text.charAt(i)))return null;}
            else if(Character.isLowSurrogate(c))return null;
        }
        return text;
    }
    /** Validate all PNG chunk CRCs and bound compressed metadata before the library materializes it. */
    private static void validatePng(File source) throws Exception {
        try(var input=new DataInputStream(new BufferedInputStream(new FileInputStream(source),65536))) {
            if(input.readLong()!=0x89504e470d0a1a0aL)throw new IOException("Invalid PNG");
            boolean header=false,data=false;int chunks=0;long consumed=8;var buffer=new byte[65536];
            while(true) {
                if(++chunks>10000)throw new LimitReached();
                long size=Integer.toUnsignedLong(input.readInt());byte[] type=input.readNBytes(4);consumed+=12;
                if(type.length!=4 || size>MAX_INPUT-consumed)throw new IOException("Invalid PNG chunk");
                for(byte c:type)if(!(c>='A' && c<='Z' || c>='a' && c<='z'))throw new IOException("Invalid PNG type");
                String name=new String(type,StandardCharsets.US_ASCII);
                if(!header && (!name.equals("IHDR") || size!=13) || header && name.equals("IHDR"))throw new IOException("Invalid PNG header");
                header=true;
                boolean metadata=name.equals("zTXt") || name.equals("iTXt") || name.equals("iCCP");
                if(!name.equals("IDAT") && size>MAX_CHUNK)throw new LimitReached();
                var saved=metadata?new ByteArrayOutputStream():null;var crc=new CRC32();crc.update(type);
                long remaining=size;
                while(remaining>0) {
                    int n=input.read(buffer,0,(int)Math.min(buffer.length,remaining));if(n<=0)throw new EOFException();
                    crc.update(buffer,0,n);if(saved!=null)saved.write(buffer,0,n);remaining-=n;
                }
                if(Integer.toUnsignedLong(input.readInt())!=crc.getValue())throw new IOException("Invalid PNG CRC");
                consumed+=size;
                if(metadata)validateCompressed(name,saved.toByteArray());
                if(name.equals("IDAT"))data=true;
                if(name.equals("IEND")) {
                    if(size!=0 || !data || input.read()!=-1)throw new IOException("Invalid PNG end");return;
                }
            }
        }
    }
    private static void validateCompressed(String type,byte[] bytes) throws Exception {
        int zero=zero(bytes,0),offset;
        if(zero<1 || zero>79)throw new IOException("Invalid PNG keyword");
        if(type.equals("iTXt")) {
            if(zero+2>=bytes.length)throw new IOException("Invalid PNG text");
            int flag=bytes[zero+1]&255,method=bytes[zero+2]&255;
            if(flag>1 || method!=0)throw new IOException("Invalid PNG compression");
            offset=zero(bytes,zero+3)+1;offset=zero(bytes,offset)+1;
            if(flag==0)return;
        } else {
            if(zero+1>=bytes.length || bytes[zero+1]!=0)throw new IOException("Invalid PNG compression");
            offset=zero+2;
        }
        var inflater=new Inflater();
        try {
            inflater.setInput(bytes,offset,bytes.length-offset);var buffer=new byte[65536];int total=0;
            while(!inflater.finished()) {
                int n=inflater.inflate(buffer);
                if(n==0 && !inflater.finished())throw new IOException("Incomplete PNG metadata");
                total+=n;if(total>MAX_CHUNK)throw new LimitReached();
            }
            if(inflater.getRemaining()!=0)throw new IOException("Trailing PNG metadata");
        } finally {inflater.end();}
    }
    private static int zero(byte[] bytes,int from) throws IOException {
        for(int i=from;i<bytes.length;i++)if(bytes[i]==0)return i;
        throw new IOException("Incomplete PNG text");
    }
    private ImageMetadataExtractor() {}
}

