import java.io.*;
import java.nio.*;
import java.nio.charset.*;
import java.util.*;

/** Bounded ISO BMFF/iTunes and 3GPP2 asset tags. */
final class MediaTagExtractor {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    static final class LimitReached extends IOException {}
    private record Field(String text,String location) {}
    private record Box(String type,long start,long end,long payload) {}
    private static final long MAX_INPUT=128L*1024*1024;
    private static final Set<String> BRANDS=Set.of("isom","iso2","iso3","iso4","iso5","iso6","mp41","mp42","M4A ","M4B ","M4V ","avc1","dash");
    private static final Set<String> THREE_G2_BRANDS = Set.of("3g2a", "3g2b", "3g2c");
    private static final Map<String,String> ASSET_LABELS = Map.of(
        "titl", "标题", "dscp", "描述", "cprt", "版权", "perf", "表演者",
        "auth", "作者", "gnre", "类型", "albm", "专辑");
    private static final Map<String,String> LABELS=Map.ofEntries(
        Map.entry("©nam","标题"),Map.entry("©ART","艺术家"),Map.entry("aART","专辑艺术家"),Map.entry("©alb","专辑"),
        Map.entry("©cmt","注释"),Map.entry("©gen","类型"),Map.entry("©day","日期"),Map.entry("©wrt","作曲者"),
        Map.entry("©too","编码工具"),Map.entry("desc","描述"),Map.entry("ldes","长描述"),Map.entry("cprt","版权"),
        Map.entry("tvsh","节目"),Map.entry("tven","集数标识"));
    private final RandomAccessFile input;
    private final boolean threeG2;
    private final List<Field> fields=new ArrayList<>();
    private int boxes,characters,metadataBytes;
    private boolean uncertain;
    private MediaTagExtractor(RandomAccessFile input, boolean threeG2) {
        this.input = input;
        this.threeG2 = threeG2;
    }
    static boolean supports(String name) {return name.endsWith(".mp4") || name.endsWith(".m4a") || name.endsWith(".3g2");}
    static boolean read(File source,Sink sink) throws Exception {
        MediaTagExtractor reader;
        try(var input=new RandomAccessFile(source,"r")) {
            if(input.length()>MAX_INPUT)throw new LimitReached();
            reader = new MediaTagExtractor(input, source.getName().toLowerCase(Locale.ROOT).endsWith(".3g2"));
            reader.root();
        }
        for(var field:reader.fields)sink.emit("mediaMetadata",field.text(),field.location());
        return !reader.uncertain;
    }
    private void root() throws Exception {
        boolean type=false,movie=false,data=false;int index=0;
        while(input.getFilePointer()<input.length()) {
            var box=box(input.length(),true);index++;
            switch(box.type()) {
                case "ftyp" -> {
                    if(type || movie || data || threeG2 && index != 1)throw new IOException("Ambiguous file type");
                    type=true;brand(box);
                }
                case "moov" -> {
                    if(!type || movie)throw new IOException("Ambiguous movie");movie=true;
                    container(box,"moov #"+index,0,0);
                }
                case "mdat" -> {if(!type)throw new IOException("Missing file type");data=true;}
                case "free","skip","wide" -> {}
                default -> uncertain=true;
            }
            input.seek(box.end());
        }
        if(!type || !movie || !data)throw new IOException("Missing media container structure");
    }
    private void brand(Box box) throws Exception {
        long length=box.end()-box.payload();
        if(length<8 || length>4096 || (length&3)!=0)throw new IOException("Invalid brands");
        String major = fourcc();
        input.readInt();
        boolean compatible3g2 = false;
        while (input.getFilePointer() < box.end()) compatible3g2 |= THREE_G2_BRANDS.contains(fourcc());
        if (threeG2 ? !compatible3g2 : !BRANDS.contains(major)) throw new IOException("Unsupported media brand");
    }
    // mode 0: moov, 1: udta, 2: meta, 3: trak. Only proven metadata paths are traversed.
    private void container(Box parent,String path,int mode,int depth) throws Exception {
        if(depth>8)throw new LimitReached();
        int index=0;boolean metaSeen=false,ilstSeen=false,handlerSeen=false,metadataHandler=false;
        while(input.getFilePointer()<parent.end()) {
            var child=box(parent.end(),false);index++;String label=path+"/"+child.type()+" #"+index;
            if(child.type().equals("hdlr") && mode==2) {
                if(handlerSeen || child.end()-child.payload()<24 || input.readInt()!=0)throw new IOException("Ambiguous metadata handler");
                handlerSeen=true;input.readInt();metadataHandler=fourcc().equals("mdir");
            }
            else if(child.type().equals("udta") && (mode==0 || mode==3))container(child,label,1,depth+1);
            else if(threeG2 && mode==0 && child.type().equals("trak"))container(child,label,3,depth+1);
            else if(threeG2 && mode==1 && (ASSET_LABELS.containsKey(child.type()) || child.type().equals("yrrc")))asset(child,label);
            else if(child.type().equals("meta") && mode<2) {
                if(metaSeen)throw new IOException("Ambiguous metadata");metaSeen=true;
                if(child.end()-child.payload()<4 || input.readInt()!=0)throw new IOException("Unsupported metadata header");
                container(child,label,2,depth+1);
            } else if(child.type().equals("ilst") && mode==2) {
                if(ilstSeen)throw new IOException("Ambiguous item list");ilstSeen=true;items(child,label);
            } else if(!(mode==3 && (child.type().equals("tkhd") || child.type().equals("mdia") ||
                child.type().equals("edts") || child.type().equals("tref"))) &&
                !Set.of("mvhd","trak","hdlr","free","skip").contains(child.type()))uncertain=true;
            input.seek(child.end());
        }
        if(ilstSeen && !metadataHandler)throw new IOException("Unsupported item-list handler");
    }
    private void asset(Box box, String path) throws Exception {
        long length = box.end() - box.payload();
        if (length < 6 || input.readInt() != 0) { uncertain = true; return; }
        if (box.type().equals("yrrc")) {
            if (length != 6) { uncertain = true; return; }
            add(Integer.toString(input.readUnsignedShort()), path + " / 录制年份");
            return;
        }
        int packedLanguage = input.readUnsignedShort();
        int first = (packedLanguage >> 10) & 31, second = (packedLanguage >> 5) & 31, third = packedLanguage & 31;
        if (packedLanguage >= 32768 || first < 1 || first > 26 || second < 1 || second > 26 || third < 1 || third > 26) {
            uncertain = true;
            return;
        }
        var value = new byte[metadataLength(length - 6)];
        input.readFully(value);
        Charset charset = StandardCharsets.UTF_8;
        int start = 0;
        if (value.length >= 2) {
            if (value[0] == (byte)0xfe && value[1] == (byte)0xff) charset = StandardCharsets.UTF_16BE;
            if (value[0] == (byte)0xff && value[1] == (byte)0xfe) charset = StandardCharsets.UTF_16LE;
            if (charset != StandardCharsets.UTF_8) start = 2;
        }
        int width = start == 0 ? 1 : 2;
        int end = start;
        while (end + width <= value.length && !(value[end] == 0 && (width == 1 || value[end + 1] == 0))) end += width;
        int tail = value.length - end - width;
        if (tail != 0 && !(tail == 1 && box.type().equals("albm"))) { uncertain = true; return; }
        String language = new String(new char[] {(char)(96 + first), (char)(96 + second), (char)(96 + third)});
        try {
            String text = charset.newDecoder().onMalformedInput(CodingErrorAction.REPORT)
                .onUnmappableCharacter(CodingErrorAction.REPORT).decode(ByteBuffer.wrap(value,start,end-start)).toString();
            if (text.indexOf('\ufffd') >= 0) { uncertain = true; return; }
            String location = path + " / " + ASSET_LABELS.get(box.type()) + " / " + language;
            if (!text.isEmpty()) add(text, location);
            if (tail == 1) add(Integer.toString(Byte.toUnsignedInt(value[value.length - 1])), location + " / 音轨编号");
        } catch (CharacterCodingException malformed) {
            uncertain = true;
        }
    }
    private int metadataLength(long length) throws LimitReached {
        if (length > 65536 || length > 1024*1024-metadataBytes) throw new LimitReached();
        metadataBytes += (int)length;
        return (int)length;
    }
    private void items(Box parent,String path) throws Exception {
        int index=0;
        while(input.getFilePointer()<parent.end()) {
            var item=box(parent.end(),false);index++;
            String name=LABELS.get(item.type());
            if(name==null) {uncertain=true;input.seek(item.end());continue;}
            int dataIndex=0;
            while(input.getFilePointer()<item.end()) {
                var data=box(item.end(),false);dataIndex++;
                if(!data.type().equals("data"))uncertain=true;
                else {
                    if(data.end()-data.payload()<8)throw new IOException("Invalid tag data");
                    int flags=input.readInt(),locale=input.readInt();long length=data.end()-input.getFilePointer();
                    int fieldLength=metadataLength(length);
                    if(flags!=1 && flags!=2)uncertain=true;
                    else {
                        var value=new byte[fieldLength];input.readFully(value);String text;
                        try {
                            text=(flags==1?StandardCharsets.UTF_8:StandardCharsets.UTF_16BE).newDecoder()
                                .onMalformedInput(CodingErrorAction.REPORT).onUnmappableCharacter(CodingErrorAction.REPORT)
                                .decode(ByteBuffer.wrap(value)).toString();
                            while(text.endsWith("\0"))text=text.substring(0,text.length()-1);
                            if(text.indexOf('\0')>=0 || text.indexOf('\ufffd')>=0)throw new IllegalArgumentException("Unconfirmed text");
                        } catch(CharacterCodingException | IllegalArgumentException invalid) {uncertain=true;input.seek(data.end());continue;}
                        if(!text.isEmpty())add(text,path+"/"+name+" ("+item.type()+") #"+index+"/data #"+dataIndex+
                            " / locale "+Integer.toUnsignedString(locale));
                    }
                }
                input.seek(data.end());
            }
            input.seek(item.end());
        }
    }
    private void add(String text,String location) throws LimitReached {
        String label="媒体元数据 / ISO BMFF / "+location;
        if(fields.size()>=8192 || text.length()+label.length()>1000000-characters)throw new LimitReached();
        fields.add(new Field(text,label));characters+=text.length()+label.length();
    }
    private Box box(long parentEnd,boolean top) throws Exception {
        if(++boxes>100000)throw new LimitReached();
        long start=input.getFilePointer();if(parentEnd-start<8)throw new EOFException();
        long size=Integer.toUnsignedLong(input.readInt());String type=fourcc();int header=8;
        if(size==1) {if(parentEnd-input.getFilePointer()<8)throw new EOFException();size=input.readLong();header=16;}
        else if(size==0) {
            if(!top || !type.equals("mdat"))throw new IOException("Unsupported zero-size box");size=parentEnd-start;
        }
        if(size<header || size>parentEnd-start)throw new IOException("Invalid media box length");
        return new Box(type,start,start+size,start+header);
    }
    private String fourcc() throws IOException {
        byte[] bytes=new byte[4];input.readFully(bytes);
        for(byte value:bytes)if((value&255)<32 || (value&255)==127)throw new IOException("Invalid media type");
        return new String(bytes,StandardCharsets.ISO_8859_1);
    }
}

