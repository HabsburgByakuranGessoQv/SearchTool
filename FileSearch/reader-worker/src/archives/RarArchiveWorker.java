import java.io.*;
import java.nio.file.*;
import java.nio.file.attribute.FileTime;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.CRC32;
import com.fasterxml.jackson.databind.ObjectMapper;
import com.github.junrar.*;
import com.github.junrar.exception.*;
import com.github.junrar.rarfile.*;
import com.github.junrar.rarfile.rar5.Rar5HostOS;
import com.github.junrar.volume.*;

/** One private input volume; no sibling lookup, passwords, filesystem links, or external executables. */
public final class RarArchiveWorker {
    private static final long MAX_BYTES=1024L*1024*1024,MAX_ARCHIVE=4L*1024*1024*1024;
    public static void main(String[] args) throws Exception {
        OfflineNetworkGuard.requireInstalled();
        if((args.length!=7 && args.length!=8) || !args[2].matches("[a-f0-9]{32}") || !args[4].matches("[A-Fa-f0-9]{64}") ||
            !Set.of("list","extract","batch").contains(args[3]) || args[3].equals("batch")!=(args.length==8))throw new IllegalArgumentException("Invalid request");
        var output=Path.of(args[1]);var request=args[2];var result=new LinkedHashMap<String,Object>();
        if(!output.getFileName().toString().equals("result-"+request+".json"))throw new IllegalArgumentException("Invalid output name");
        result.put("protocol",1);result.put("requestId",request);result.put("terminal",true);
        try {
            try(var source=new RandomAccessFile(args[0],"r")) {
                if(source.length()>MAX_ARCHIVE)throw new IOException("ContentLimitReached");
                var digest=MessageDigest.getInstance("SHA-256");var buffer=new byte[65536];int count;
                while((count=source.read(buffer))!=-1)digest.update(buffer,0,count);
                var hash=HexFormat.of().withUpperCase().formatHex(digest.digest());
                if(!hash.equalsIgnoreCase(args[4]))throw new IOException("SourceChanged");
                result.put("sourceHash",hash);RarArchiveStructure.verify(source);
            }
            VolumeManager single=(owner,previous)-> {
                if(previous!=null)throw new IOException("UnsupportedMember");
                return new FileVolume(owner,new File(args[0]));
            };
            try(var archive=new Archive(single,ArchiveOptions.builder().maxDictionarySize(64L*1024*1024).build())) {
                var entries=validate(archive);
                boolean listing=args[3].equals("list"),batch=args[3].equals("batch");
                int limit=listing?Integer.parseInt(args[5]):100000;
                if(limit<1 || limit>100000)throw new IOException("InvalidEntryLimit");
                long maximum=listing?MAX_BYTES:Long.parseLong(args[6]);
                long totalMaximum=batch?Long.parseLong(args[7]):maximum;
                if(maximum<1 || maximum>MAX_BYTES || totalMaximum<1 || totalMaximum>MAX_BYTES)throw new IOException("InvalidMemberLimit");
                var requested=new TreeSet<Integer>();
                if(!listing)for(var part:args[5].split(",",-1)) {
                    if(requested.size()>=256 || !requested.add(index(part)))throw new IOException("InvalidEntryLimit");
                }
                if(!listing && !batch && requested.size()!=1)throw new IOException("InvalidEntryLimit");
                var values=new ArrayList<Map<String,Object>>();long[] decoded={0};long written=0;
                for(int i=0;i<entries.size();i++) {
                    var entry=entries.get(i);var name=name(entry);boolean selected=requested.contains(i);String failure=null;
                    if(selected) {
                        if(entry.isDirectory() || special(entry))failure="UnsupportedMember";
                        else if(entry.getFullUnpackSize()>maximum || entry.getFullUnpackSize()>totalMaximum-written)failure="ContentLimitReached";
                    }
                    var value=new LinkedHashMap<String,Object>();
                    if(selected && failure==null) {
                        var id=batch?request+"-"+i:request;var temporary=output.resolveSibling("member-"+id+".part");
                        var destination=output.resolveSibling("member-"+id+".bin");
                        try(var target=Files.newOutputStream(temporary,StandardOpenOption.CREATE_NEW)) {drain(archive,entry,target,decoded);}
                        Files.move(temporary,destination,StandardCopyOption.ATOMIC_MOVE);written+=entry.getFullUnpackSize();
                        value.put("index",i);value.put("name",name);value.put("status","complete");value.put("size",entry.getFullUnpackSize());
                        value.put("nameUncertain",uncertain(entry));value.put("file",destination.getFileName().toString());
                    } else {
                        if(selected && !batch)throw new IOException(failure);
                        drain(archive,entry,OutputStream.nullOutputStream(),decoded);
                        if(selected) {value.put("index",i);value.put("status","failed");value.put("reason",failure);}
                    }
                    if(listing && i<limit)values.add(metadata(entry,i));else if(selected)values.add(value);
                }
                if(!listing)for(int missing:requested.tailSet(entries.size())) {
                    var value=new LinkedHashMap<String,Object>();value.put("index",missing);value.put("status","failed");
                    value.put("reason","UnsupportedMember");values.add(value);
                }
                if(listing) {
                    boolean partial=entries.size()>limit;result.put("entries",values);result.put("status",partial?"partial":"complete");
                    if(partial)result.put("reason","EntryLimitReached");
                } else if(batch) {result.put("entries",values);result.put("status","complete");}
                else {
                    var value=values.get(0);if(!"complete".equals(value.get("status")))throw new IOException((String)value.get("reason"));result.putAll(value);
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
    private static List<FileHeader> validate(Archive archive) throws Exception {
        if(archive.getFormat()!=RarFormat.RAR15 && archive.getFormat()!=RarFormat.RAR50 || archive.hasBrokenHeaders())throw new IOException("CorruptMember");
        if(archive.isPasswordProtected())throw new IOException("PasswordRequired");
        if(archive.getMainHeader()!=null && archive.getMainHeader().isMultiVolume())throw new IOException("UnsupportedMember");
        var entries=archive.getFileHeaders();if(entries.size()>100000)throw new IOException("ContentLimitReached");
        int names=0;long total=0;boolean solid=archive.getMainHeader()!=null && archive.getMainHeader().isSolid(),special=false;
        for(var entry:entries) {
            if(entry.isBrokenHeader() || entry.isSplitBefore() || entry.isSplitAfter() || entry.isUnpSizeUnknown())throw new IOException("UnsupportedMember");
            long size=entry.getFullUnpackSize();
            if(size<0 || entry.getFullPackSize()<0 || size>MAX_BYTES-total)throw new IOException("ContentLimitReached");total+=size;
            if(entry.isDirectory() && (size!=0 || entry.getFullPackSize()!=0))throw new IOException("CorruptMember");
            var name=name(entry);if(name.length()>1000000-names)throw new IOException("ContentLimitReached");names+=name.length();
            solid|=entry.isSolid();special|=special(entry);
        }
        // The library may internally skip predecessors. Do not let a special entry create an unmetered solid gap.
        if(solid && special)throw new IOException("UnsupportedMember");
        return entries;
    }
    private static void drain(Archive archive,FileHeader entry,OutputStream target,long[] total) throws Exception {
        if(entry.isDirectory() || special(entry))return;
        var guard=new VerifiedOutput(target,entry.getFullUnpackSize(),total);archive.extractFile(entry,guard);guard.finish(entry);
    }
    private static final class VerifiedOutput extends OutputStream {
        private final OutputStream target;private final long expected;private final long[] total;
        private final CRC32 crc=new CRC32();private long written;
        VerifiedOutput(OutputStream target,long expected,long[] total) {this.target=target;this.expected=expected;this.total=total;}
        @Override public void write(int value) throws IOException {write(new byte[]{(byte)value},0,1);}
        @Override public void write(byte[] value,int offset,int count) throws IOException {
            Objects.checkFromIndexSize(offset,count,value.length);
            if(count>expected-written)throw new IOException("CorruptMember");
            if(count>MAX_BYTES-total[0])throw new IOException("ContentLimitReached");
            target.write(value,offset,count);crc.update(value,offset,count);written+=count;total[0]+=count;
        }
        void finish(FileHeader entry) throws IOException {
            if(written!=expected || entry.hasFileCrc() && crc.getValue()!=Integer.toUnsignedLong(entry.getFileCRC()))throw new IOException("CorruptMember");
        }
    }
    private static Map<String,Object> metadata(FileHeader entry,int index) throws IOException {
        var value=new LinkedHashMap<String,Object>();value.put("index",index);value.put("name",name(entry));
        value.put("size",entry.getFullUnpackSize());value.put("compressedSize",entry.getFullPackSize());
        value.put("directory",entry.isDirectory());value.put("link",special(entry));value.put("encrypted",false);value.put("nameUncertain",uncertain(entry));
        // RAR4 DOS local timestamps do not identify an instant. Do not borrow the worker's timezone.
        boolean utc=entry.isRar5Container();
        value.put("modifiedUtcMillis",utc?time(entry.getLastModifiedTime()):null);
        value.put("createdUtcMillis",utc?time(entry.getCreationTime()):null);value.put("accessedUtcMillis",utc?time(entry.getLastAccessTime()):null);
        value.put("dosAttributes",windows(entry) && ((entry.getFileAttr()&0x10)!=0)==entry.isDirectory()?entry.getFileAttr()&0x27:null);return value;
    }
    private static boolean windows(FileHeader entry) {
        return entry.isRar5Container()?entry.getRar5HostOS()==Rar5HostOS.WINDOWS:
            entry.getHostOS()==HostSystem.win32 || entry.getHostOS()==HostSystem.msdos || entry.getHostOS()==HostSystem.os2;
    }
    private static boolean special(FileHeader entry) {
        if(entry.getRedirection()!=null)return true;
        if(windows(entry))return (entry.getFileAttr()&0x400)!=0;
        boolean unix=entry.isRar5Container()?entry.getRar5HostOS()==Rar5HostOS.UNIX:entry.getHostOS()==HostSystem.unix;
        if(!unix)return true;
        int mode=entry.getFileAttr()&0xf000;
        return mode!=0x8000 && mode!=0x4000 || (mode==0x4000)!=entry.isDirectory();
    }
    private static String name(FileHeader entry) throws IOException {
        var value=entry.getFileName();
        if(value==null || value.isEmpty() || value.length()>32767 || value.indexOf('\0')>=0)throw new IOException("InvalidEntryName");return value;
    }
    private static boolean uncertain(FileHeader entry) {
        if(entry.getFileName().indexOf('\ufffd')>=0)return true;
        if(entry.isRar5Container())return false;
        // The legacy decoder can fall back from a malformed Unicode name to an OEM label.
        if(entry.isUnicode())return true;
        var bytes=entry.getFileNameByteArray();if(bytes!=null)for(byte value:bytes)if(value<0)return true;return false;
    }
    private static Long time(FileTime value) {if(value==null)return null;long millis=value.toMillis();return millis>=-62135596800000L && millis<=253402300799999L?millis:null;}
    private static int index(String raw) throws IOException {
        try {int value=Integer.parseInt(raw);if(value>=0 && value<100000)return value;}catch(NumberFormatException invalid) {}throw new IOException("InvalidEntryLimit");
    }
    private static String reason(Exception failure) {
        var known=Set.of("SourceChanged","InvalidEntryLimit","InvalidEntryName","InvalidMemberLimit","UnsupportedMember","ContentLimitReached","CorruptMember","PasswordRequired");
        int depth=0;
        for(Throwable cause=failure;cause!=null && depth++<16;cause=cause.getCause()) {
            if(cause instanceof UnsupportedDictionarySizeException)return "ContentLimitReached";
            if(cause instanceof UnsupportedRarEncryptedException || cause instanceof WrongPasswordException)return "PasswordRequired";
            var message=cause.getMessage();if(message!=null && known.contains(message))return message;
        }
        return "ArchiveReadFailed";
    }
    private RarArchiveWorker() {}
}
