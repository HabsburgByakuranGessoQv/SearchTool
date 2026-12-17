import java.io.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.commons.compress.compressors.bzip2.BZip2CompressorInputStream;
import org.tukaani.xz.SingleXZInputStream;

/** A single BZIP2 or XZ stream is one opaque member. No recursive TAR or concatenated stream expansion. */
public final class SingleStreamArchiveWorker {
    private static final long MAX_MEMBER=1024L*1024*1024,MAX_ARCHIVE=4L*1024*1024*1024;
    public static void main(String[] args) throws Exception {
        OfflineNetworkGuard.requireInstalled();
        if((args.length!=8 && args.length!=9) || !args[2].matches("[a-f0-9]{32}") || !args[4].matches("[A-Fa-f0-9]{64}") ||
            !Set.of("list","extract","batch").contains(args[3]) || args[3].equals("batch")!=(args.length==9) ||
            args[7].isEmpty() || args[7].length()>32767 || args[7].indexOf('\0')>=0)throw new IllegalArgumentException("Invalid request");
        var output=Path.of(args[1]);var request=args[2];var result=new LinkedHashMap<String,Object>();
        if(!output.getFileName().toString().equals("result-"+request+".json"))throw new IllegalArgumentException("Invalid output name");
        result.put("protocol",1);result.put("requestId",request);result.put("terminal",true);
        try {
            var source=Path.of(args[0]);long compressed=Files.size(source);
            if(compressed>MAX_ARCHIVE)throw new IOException("ContentLimitReached");
            var digest=MessageDigest.getInstance("SHA-256");var buffer=new byte[65536];int count;
            try(var input=Files.newInputStream(source)) {while((count=input.read(buffer))!=-1)digest.update(buffer,0,count);}
            var hash=HexFormat.of().withUpperCase().formatHex(digest.digest());
            if(!hash.equalsIgnoreCase(args[4]))throw new IOException("SourceChanged");result.put("sourceHash",hash);
            boolean xz=args[0].toLowerCase(Locale.ROOT).endsWith(".xz");
            if(!xz && !args[0].toLowerCase(Locale.ROOT).endsWith(".bz2"))throw new IOException("ArchiveReadFailed");
            try(var input=new BufferedInputStream(Files.newInputStream(source),65536);
                InputStream decoded=xz?new SingleXZInputStream(input,65536,true):new BZip2CompressorInputStream(input,false)) {
                if(args[3].equals("list")) {
                    int maximum=Integer.parseInt(args[5]);if(maximum<1 || maximum>100000)throw new IOException("InvalidEntryLimit");
                    long size=inflate(input,decoded,xz,OutputStream.nullOutputStream(),MAX_MEMBER);
                    var value=new LinkedHashMap<String,Object>();
                    value.put("index",0);value.put("name",args[7]);value.put("size",size);value.put("compressedSize",compressed);
                    value.put("directory",false);value.put("link",false);value.put("encrypted",false);value.put("nameUncertain",args[7].indexOf('\ufffd')>=0);
                    value.put("modifiedUtcMillis",null);value.put("createdUtcMillis",null);value.put("accessedUtcMillis",null);value.put("dosAttributes",null);
                    result.put("entries",List.of(value));result.put("status","complete");
                } else {
                    long maximum=Long.parseLong(args[6]);if(maximum<1 || maximum>MAX_MEMBER)throw new IOException("InvalidMemberLimit");
                    if(args[3].equals("extract")) {
                        if(index(args[5])!=0)throw new IOException("UnsupportedMember");
                        extract(input,decoded,xz,args[7],maximum,output,request,result);
                    } else {
                        long total=Long.parseLong(args[8]);if(total<1 || total>MAX_MEMBER)throw new IOException("InvalidMemberLimit");
                        var requested=new TreeSet<Integer>();var parts=args[5].split(",",-1);
                        if(parts.length<1 || parts.length>256)throw new IOException("InvalidEntryLimit");
                        for(var part:parts)if(!requested.add(index(part)))throw new IOException("InvalidEntryLimit");
                        var entries=new ArrayList<Map<String,Object>>();
                        for(int entry:requested) {
                            var value=new LinkedHashMap<String,Object>();value.put("index",entry);
                            try {
                                if(entry!=0)throw new IOException("UnsupportedMember");
                                extract(input,decoded,xz,args[7],Math.min(maximum,total),output,request+"-0",value);
                            } catch(Exception failure) {
                                value.clear();value.put("index",entry);value.put("status","failed");value.put("reason",reason(failure));
                            }
                            entries.add(value);
                        }
                        result.put("entries",entries);result.put("status","complete");
                    }
                }
            }
        } catch(Exception failure) {
            var hash=result.get("sourceHash");result.clear();result.put("protocol",1);result.put("requestId",request);result.put("terminal",true);
            if(hash!=null)result.put("sourceHash",hash);result.put("status","failed");result.put("reason",reason(failure));
        }
        var temporary=output.resolveSibling(output.getFileName()+".writing");
        try(var target=Files.newOutputStream(temporary,StandardOpenOption.CREATE_NEW)) {new ObjectMapper().writeValue(target,result);}
        Files.move(temporary,output,StandardCopyOption.ATOMIC_MOVE);
    }
    private static long inflate(InputStream input,InputStream decoded,boolean xz,OutputStream output,long maximum) throws IOException {
        var buffer=new byte[65536];long total=0;int count;
        while((count=decoded.read(buffer))!=-1) {
            if(count==0)throw new IOException("CorruptMember");
            if(count>maximum-total)throw new IOException("ContentLimitReached");
            output.write(buffer,0,count);total+=count;
        }
        int padding=0,value;
        while((value=input.read())!=-1) {
            if(!xz || value!=0)throw new IOException("CorruptMember");
            if(++padding>65536)throw new IOException("ContentLimitReached");
        }
        if((padding&3)!=0)throw new IOException("CorruptMember");
        return total;
    }
    private static void extract(InputStream input,InputStream decoded,boolean xz,String name,long maximum,Path output,String id,Map<String,Object> result) throws IOException {
        var temporary=output.resolveSibling("member-"+id+".part");var destination=output.resolveSibling("member-"+id+".bin");long size;
        try(var target=Files.newOutputStream(temporary,StandardOpenOption.CREATE_NEW)) {size=inflate(input,decoded,xz,target,maximum);}
        Files.move(temporary,destination,StandardCopyOption.ATOMIC_MOVE);
        result.put("status","complete");result.put("index",0);result.put("name",name);result.put("nameUncertain",name.indexOf('\ufffd')>=0);
        result.put("size",size);result.put("file",destination.getFileName().toString());
    }
    private static int index(String raw) throws IOException {
        try {int value=Integer.parseInt(raw);if(value>=0 && value<100000)return value;}catch(NumberFormatException invalid) {}throw new IOException("InvalidEntryLimit");
    }
    private static String reason(Exception failure) {
        if(failure instanceof org.tukaani.xz.MemoryLimitException)return "ContentLimitReached";
        var value=failure.getMessage();
        return Set.of("SourceChanged","InvalidEntryLimit","InvalidEntryName","InvalidMemberLimit","UnsupportedMember","ContentLimitReached","CorruptMember")
            .contains(value==null?"":value)?value:"ArchiveReadFailed";
    }
    private SingleStreamArchiveWorker() {}
}
