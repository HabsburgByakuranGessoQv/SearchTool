import java.io.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.*;
import com.fasterxml.jackson.databind.ObjectMapper;

/** One GZIP stream is one opaque member. CRC, ISIZE and trailing bytes are checked before publication. */
public final class GzipArchiveWorker {
    private static final long MAX_MEMBER=1024L*1024*1024,MAX_ARCHIVE=4L*1024*1024*1024;
    private record Header(String name,boolean uncertain,Long modified) {}
    public static void main(String[] args) throws Exception {
        OfflineNetworkGuard.requireInstalled();
        if((args.length!=8 && args.length!=9) || !args[2].matches("[a-f0-9]{32}") || !args[4].matches("[A-Fa-f0-9]{64}") ||
            !Set.of("list","extract","batch").contains(args[3]) || args[3].equals("batch")!=(args.length==9) ||
            args[7].isEmpty() || args[7].length()>32767 || args[7].indexOf('\0')>=0)throw new IllegalArgumentException("Invalid request");
        var output=Path.of(args[1]);var request=args[2];var result=new LinkedHashMap<String,Object>();
        if(!output.getFileName().toString().equals("result-"+request+".json"))throw new IllegalArgumentException("Invalid output name");
        result.put("protocol",1);result.put("requestId",request);result.put("terminal",true);
        try(var source=new RandomAccessFile(args[0],"r")) {
            if(source.length()<18 || source.length()>MAX_ARCHIVE)throw new IOException("ArchiveReadFailed");
            var hash=MessageDigest.getInstance("SHA-256");var buffer=new byte[65536];int count;
            while((count=source.read(buffer))!=-1)hash.update(buffer,0,count);
            var digest=HexFormat.of().withUpperCase().formatHex(hash.digest());
            if(!digest.equalsIgnoreCase(args[4]))throw new IOException("SourceChanged");
            result.put("sourceHash",digest);source.seek(0);
            var header=header(source,args[7]);
            if(args[3].equals("list")) {
                int maximum=Integer.parseInt(args[5]);
                if(maximum<1 || maximum>100000)throw new IOException("InvalidEntryLimit");
                long size=inflate(source,OutputStream.nullOutputStream(),MAX_MEMBER);
                var value=new LinkedHashMap<String,Object>();
                value.put("index",0);value.put("name",header.name());value.put("size",size);value.put("compressedSize",source.length());
                value.put("directory",false);value.put("link",false);value.put("encrypted",false);value.put("nameUncertain",header.uncertain());
                value.put("modifiedUtcMillis",header.modified());value.put("createdUtcMillis",null);value.put("accessedUtcMillis",null);value.put("dosAttributes",null);
                result.put("entries",List.of(value));result.put("status","complete");
            } else {
                long maximum=Long.parseLong(args[6]);
                if(maximum<1 || maximum>MAX_MEMBER)throw new IOException("InvalidMemberLimit");
                if(args[3].equals("extract")) {
                    if(index(args[5])!=0)throw new IOException("UnsupportedMember");
                    extract(source,header,maximum,output,request,result);
                } else {
                    long total=Long.parseLong(args[8]);
                    if(total<1 || total>MAX_MEMBER)throw new IOException("InvalidMemberLimit");
                    var parts=args[5].split(",",-1);var requested=new TreeSet<Integer>();
                    if(parts.length<1 || parts.length>256)throw new IOException("InvalidEntryLimit");
                    for(var part:parts)if(!requested.add(index(part)))throw new IOException("InvalidEntryLimit");
                    var entries=new ArrayList<Map<String,Object>>();
                    for(int entry:requested) {
                        var value=new LinkedHashMap<String,Object>();value.put("index",entry);
                        try {
                            if(entry!=0)throw new IOException("UnsupportedMember");
                            extract(source,header,Math.min(maximum,total),output,request+"-0",value);
                        } catch(Exception failure) {
                            if(entry==0) {
                                Files.deleteIfExists(output.resolveSibling("member-"+request+"-0.part"));
                                Files.deleteIfExists(output.resolveSibling("member-"+request+"-0.bin"));
                            }
                            value.clear();value.put("index",entry);value.put("status","failed");value.put("reason",reason(failure));
                        }
                        entries.add(value);
                    }
                    result.put("entries",entries);result.put("status","complete");
                }
            }
        } catch(Exception failure) {
            var hash=result.get("sourceHash");result.clear();result.put("protocol",1);result.put("requestId",request);result.put("terminal",true);
            if(hash!=null)result.put("sourceHash",hash);
            result.put("status","failed");result.put("reason",reason(failure));
        }
        var temporary=output.resolveSibling(output.getFileName()+".writing");
        try(var target=Files.newOutputStream(temporary,StandardOpenOption.CREATE_NEW)) {new ObjectMapper().writeValue(target,result);}
        Files.move(temporary,output,StandardCopyOption.ATOMIC_MOVE);
    }
    private static Header header(RandomAccessFile source,String fallback) throws IOException {
        var crc=new CRC32();int[] count={0};
        if(headerByte(source,crc,count)!=0x1f || headerByte(source,crc,count)!=0x8b || headerByte(source,crc,count)!=8)throw new IOException("ArchiveReadFailed");
        int flags=headerByte(source,crc,count);
        if((flags&0xe0)!=0)throw new IOException("ArchiveReadFailed");
        long seconds=0;for(int i=0;i<4;i++)seconds|=(long)headerByte(source,crc,count)<<(i*8);
        headerByte(source,crc,count);headerByte(source,crc,count);
        if((flags&4)!=0) {
            int length=headerByte(source,crc,count)|(headerByte(source,crc,count)<<8);
            for(int i=0;i<length;i++)headerByte(source,crc,count);
        }
        var name=new StringBuilder();boolean uncertain=false;
        if((flags&8)!=0) {
            int value;
            while((value=headerByte(source,crc,count))!=0) {
                if(name.length()>=32767)throw new IOException("InvalidEntryName");
                name.append((char)value);uncertain |= value>=128;
            }
        }
        if((flags&16)!=0)while(headerByte(source,crc,count)!=0) {}
        if((flags&2)!=0) {
            if(count[0]>65534)throw new IOException("ArchiveReadFailed");
            int expected=readByte(source)|(readByte(source)<<8);
            if(expected!=(crc.getValue()&0xffff))throw new IOException("CorruptMember");
        }
        var label=name.isEmpty()?fallback:name.toString();
        return new Header(label,uncertain || label.indexOf('\ufffd')>=0,seconds==0?null:seconds*1000);
    }
    private static int headerByte(RandomAccessFile source,CRC32 crc,int[] count) throws IOException {
        if(++count[0]>65536)throw new IOException("ArchiveReadFailed");
        int value=readByte(source);crc.update(value);return value;
    }
    private static int readByte(RandomAccessFile source) throws IOException {
        int value=source.read();if(value<0)throw new IOException("CorruptMember");return value;
    }
    private static long uint32(RandomAccessFile source) throws IOException {
        long value=0;for(int i=0;i<4;i++)value|=(long)readByte(source)<<(i*8);return value;
    }
    private static long inflate(RandomAccessFile source,OutputStream target,long maximum) throws IOException {
        var inflater=new Inflater(true);var crc=new CRC32();var input=new byte[65536];var output=new byte[65536];long total=0;
        try {
            while(!inflater.finished()) {
                if(inflater.needsInput()) {
                    int count=source.read(input);if(count<0)throw new IOException("CorruptMember");
                    inflater.setInput(input,0,count);
                }
                int count;
                try {count=inflater.inflate(output);}catch(DataFormatException invalid) {throw new IOException("CorruptMember");}
                if(count>0) {
                    if(count>maximum-total)throw new IOException("ContentLimitReached");
                    target.write(output,0,count);crc.update(output,0,count);total+=count;
                } else if(inflater.needsDictionary() || !inflater.needsInput() && !inflater.finished())throw new IOException("CorruptMember");
            }
            source.seek(source.getFilePointer()-inflater.getRemaining());
            if(uint32(source)!=crc.getValue() || uint32(source)!=total || source.getFilePointer()!=source.length())throw new IOException("CorruptMember");
            return total;
        } finally {inflater.end();}
    }
    private static void extract(RandomAccessFile source,Header header,long maximum,Path output,String id,Map<String,Object> result) throws IOException {
        var temporary=output.resolveSibling("member-"+id+".part");var destination=output.resolveSibling("member-"+id+".bin");long size;
        try(var target=Files.newOutputStream(temporary,StandardOpenOption.CREATE_NEW)) {size=inflate(source,target,maximum);}
        Files.move(temporary,destination,StandardCopyOption.ATOMIC_MOVE);
        result.put("status","complete");result.put("index",0);result.put("name",header.name());result.put("nameUncertain",header.uncertain());
        result.put("size",size);result.put("file",destination.getFileName().toString());
    }
    private static int index(String raw) throws IOException {
        try {int value=Integer.parseInt(raw);if(value>=0 && value<100000)return value;}catch(NumberFormatException invalid) {}
        throw new IOException("InvalidEntryLimit");
    }
    private static String reason(Exception failure) {
        var value=failure.getMessage();
        return Set.of("SourceChanged","InvalidEntryLimit","InvalidEntryName","InvalidMemberLimit","UnsupportedMember","ContentLimitReached","CorruptMember")
            .contains(value==null?"":value)?value:"ArchiveReadFailed";
    }
    private GzipArchiveWorker() {}
}

