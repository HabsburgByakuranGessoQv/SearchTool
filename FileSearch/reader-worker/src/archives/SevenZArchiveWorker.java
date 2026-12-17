import java.io.*;
import java.nio.file.*;
import java.nio.file.attribute.FileTime;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.CRC32;
import com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.commons.compress.PasswordRequiredException;
import org.apache.commons.compress.MemoryLimitException;
import org.apache.commons.compress.archivers.sevenz.*;

/** Sequential verification bounds preceding solid data as well as requested output. Never supplies a password. */
public final class SevenZArchiveWorker {
    private static final int MAX_ENTRIES=100000,MAX_NAMES=1000000;
    private static final long MAX_BYTES=1024L*1024*1024,MAX_ARCHIVE=4L*1024*1024*1024;
    public static void main(String[] args) throws Exception {
        OfflineNetworkGuard.requireInstalled();
        if((args.length!=7 && args.length!=8) || !args[2].matches("[a-f0-9]{32}") || !args[4].matches("[A-Fa-f0-9]{64}") ||
            !Set.of("list","extract","batch").contains(args[3]) || args[3].equals("batch")!=(args.length==8))throw new IllegalArgumentException("Invalid request");
        var output=Path.of(args[1]);var request=args[2];var result=new LinkedHashMap<String,Object>();
        if(!output.getFileName().toString().equals("result-"+request+".json"))throw new IllegalArgumentException("Invalid output name");
        result.put("protocol",1);result.put("requestId",request);result.put("terminal",true);
        try(var source=new RandomAccessFile(args[0],"r")) {
            if(source.length()>MAX_ARCHIVE)throw new IOException("ContentLimitReached");
            var digest=MessageDigest.getInstance("SHA-256");var buffer=new byte[65536];int count;
            while((count=source.read(buffer))!=-1)digest.update(buffer,0,count);
            var hash=HexFormat.of().withUpperCase().formatHex(digest.digest());
            if(!hash.equalsIgnoreCase(args[4]))throw new IOException("SourceChanged");
            result.put("sourceHash",hash);source.seek(0);
            var options=SevenZFileOptions.builder().withMaxMemoryLimitInKb(65536)
                .withTryToRecoverBrokenArchives(false).withUseDefaultNameForUnnamedEntries(false).build();
            try(var archive=new SevenZFile(source.getChannel(),"staged 7Z",options)) {
                if(args[3].equals("list")) {
                    int maximum=Integer.parseInt(args[5]);if(maximum<1 || maximum>MAX_ENTRIES)throw new IOException("InvalidEntryLimit");
                    list(archive,maximum,result);
                } else {
                    long maximum=Long.parseLong(args[6]);if(maximum<1 || maximum>MAX_BYTES)throw new IOException("InvalidMemberLimit");
                    var requested=new TreeSet<Integer>();
                    if(args[3].equals("extract"))requested.add(index(args[5]));
                    else {
                        var parts=args[5].split(",",-1);if(parts.length<1 || parts.length>256)throw new IOException("InvalidEntryLimit");
                        for(var part:parts)if(!requested.add(index(part)))throw new IOException("InvalidEntryLimit");
                    }
                    long total=args[3].equals("batch")?Long.parseLong(args[7]):maximum;
                    if(total<1 || total>MAX_BYTES)throw new IOException("InvalidMemberLimit");
                    extract(archive,requested,maximum,total,output,request,args[3].equals("batch"),result);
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
    private static void list(SevenZFile archive,int maximum,Map<String,Object> result) throws IOException {
        var values=new ArrayList<Map<String,Object>>();long[] decoded={0};int names=0;
        boolean partial=false;SevenZArchiveEntry entry;
        while((entry=archive.getNextEntry())!=null) {
            var name=name(entry);
            if(values.size()>=maximum || name.length()>MAX_NAMES-names) {partial=true;break;}
            names+=name.length();drain(archive,entry,OutputStream.nullOutputStream(),decoded);
            var value=new LinkedHashMap<String,Object>();
            value.put("index",values.size());value.put("name",name);value.put("size",entry.getSize());value.put("compressedSize",-1);
            value.put("directory",entry.isDirectory());value.put("link",special(entry));value.put("encrypted",false);value.put("nameUncertain",name.indexOf('\ufffd')>=0);
            value.put("modifiedUtcMillis",entry.getHasLastModifiedDate()?time(entry.getLastModifiedTime()):null);
            value.put("createdUtcMillis",entry.getHasCreationDate()?time(entry.getCreationTime()):null);
            value.put("accessedUtcMillis",entry.getHasAccessDate()?time(entry.getAccessTime()):null);
            value.put("dosAttributes",attributes(entry));values.add(value);
        }
        result.put("entries",values);result.put("status",partial?"partial":"complete");
        if(partial)result.put("reason","EntryLimitReached");
    }
    private static void extract(SevenZFile archive,SortedSet<Integer> requested,long maximum,long totalMaximum,Path output,
        String request,boolean batch,Map<String,Object> result) throws IOException {
        var values=new ArrayList<Map<String,Object>>();long[] decoded={0};long written=0;int index=0,names=0;SevenZArchiveEntry entry;
        while((entry=archive.getNextEntry())!=null) {
            if(index>=MAX_ENTRIES)throw new IOException("ContentLimitReached");
            var name=name(entry);if(name.length()>MAX_NAMES-names)throw new IOException("ContentLimitReached");names+=name.length();
            boolean selected=requested.contains(index);var value=new LinkedHashMap<String,Object>();String failure=null;
            if(selected) {
                if(entry.isDirectory() || special(entry))failure="UnsupportedMember";
                else if(entry.getSize()>maximum || entry.getSize()>totalMaximum-written)failure="ContentLimitReached";
            }
            if(selected && failure==null) {
                var id=batch?request+"-"+index:request;
                var temporary=output.resolveSibling("member-"+id+".part");var destination=output.resolveSibling("member-"+id+".bin");
                try(var target=Files.newOutputStream(temporary,StandardOpenOption.CREATE_NEW)) {drain(archive,entry,target,decoded);}
                Files.move(temporary,destination,StandardCopyOption.ATOMIC_MOVE);written+=entry.getSize();
                value.put("index",index);value.put("status","complete");value.put("name",name);
                value.put("nameUncertain",name.indexOf('\ufffd')>=0);value.put("size",entry.getSize());value.put("file",destination.getFileName().toString());
            } else {
                if(selected && !batch)throw new IOException(failure);
                drain(archive,entry,OutputStream.nullOutputStream(),decoded);
                if(selected) {value.put("index",index);value.put("status","failed");value.put("reason",failure);}
            }
            if(selected)values.add(value);index++;
        }
        for(int missing:requested.tailSet(index)) {
            var value=new LinkedHashMap<String,Object>();value.put("index",missing);value.put("status","failed");value.put("reason","UnsupportedMember");values.add(value);
        }
        if(batch) {result.put("entries",values);result.put("status","complete");}
        else {
            var value=values.get(0);
            if(!"complete".equals(value.get("status")))throw new IOException((String)value.get("reason"));
            result.putAll(value);
        }
    }
    private static void drain(SevenZFile archive,SevenZArchiveEntry entry,OutputStream target,long[] total) throws IOException {
        long expected=entry.getSize();
        if(expected<0)throw new IOException("CorruptMember");
        if(expected>MAX_BYTES-total[0])throw new IOException("ContentLimitReached");
        var buffer=new byte[65536];var crc=new CRC32();long read=0;int count;
        while((count=archive.read(buffer))!=-1) {
            if(count>expected-read || count>MAX_BYTES-total[0])throw new IOException("CorruptMember");
            target.write(buffer,0,count);crc.update(buffer,0,count);read+=count;total[0]+=count;
        }
        if(read!=expected || entry.getHasCrc() && entry.getCrcValue()!=crc.getValue())throw new IOException("CorruptMember");
    }
    private static String name(SevenZArchiveEntry entry) throws IOException {
        var value=entry.getName();
        if(value==null || value.isEmpty() || value.length()>32767 || value.indexOf('\0')>=0)throw new IOException("InvalidEntryName");
        return value;
    }
    private static boolean special(SevenZArchiveEntry entry) {
        if(entry.isAntiItem())return true;
        if(!entry.getHasWindowsAttributes())return false;
        int value=entry.getWindowsAttributes(),mode=(value>>>16)&0xf000;
        return (value&0x400)!=0 || mode!=0 && mode!=0x8000 && mode!=0x4000 ||
            mode==0x4000 && !entry.isDirectory() || mode==0x8000 && entry.isDirectory();
    }
    private static Integer attributes(SevenZArchiveEntry entry) {
        if(!entry.getHasWindowsAttributes())return null;
        int value=entry.getWindowsAttributes()&0xffff;
        if(((value&0x10)!=0)!=entry.isDirectory())return null;
        return value&0x27;
    }
    private static Long time(FileTime value) {
        if(value==null)return null;
        long millis=value.toMillis();return millis>=-62135596800000L && millis<=253402300799999L?millis:null;
    }
    private static int index(String raw) throws IOException {
        try {int value=Integer.parseInt(raw);if(value>=0 && value<MAX_ENTRIES)return value;}catch(NumberFormatException invalid) {}
        throw new IOException("InvalidEntryLimit");
    }
    private static String reason(Exception failure) {
        if(failure instanceof PasswordRequiredException)return "PasswordRequired";
        if(failure instanceof MemoryLimitException)return "ContentLimitReached";
        var value=failure.getMessage();
        return Set.of("SourceChanged","InvalidEntryLimit","InvalidEntryName","InvalidMemberLimit","UnsupportedMember","ContentLimitReached","CorruptMember")
            .contains(value==null?"":value)?value:"ArchiveReadFailed";
    }
    private SevenZArchiveWorker() {}
}

