import java.io.*;
import java.nio.*;
import java.nio.charset.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import com.fasterxml.jackson.databind.ObjectMapper;

/** Bounded V7/USTAR reader with declared PAX/GNU names. Names are opaque; sparse layouts are not guessed. */
public final class TarArchiveWorker {
    private static final int MAX_ENTRIES=100000, MAX_NAMES=1000000;
    private static final long MAX_MEMBER=1024L*1024*1024, MAX_ARCHIVE=4L*1024*1024*1024;
    private record Entry(int index,String name,long size,long offset,boolean directory,boolean unsupported,Long modified) {}
    private record Listing(List<Entry> entries,boolean partial) {}

    public static void main(String[] args) throws Exception {
        OfflineNetworkGuard.requireInstalled();
        if((args.length!=7 && args.length!=8) || !args[2].matches("[a-f0-9]{32}") || !args[4].matches("[A-Fa-f0-9]{64}") ||
            !Set.of("list","extract","batch").contains(args[3]) || args[3].equals("batch")!=(args.length==8))
            throw new IllegalArgumentException("Invalid request");
        var input=new File(args[0]);var output=Path.of(args[1]);var requestId=args[2];
        if(!output.getFileName().toString().equals("result-"+requestId+".json"))throw new IllegalArgumentException("Invalid output name");
        var result=new LinkedHashMap<String,Object>();
        result.put("protocol",1);result.put("requestId",requestId);result.put("terminal",true);
        try(var expanded=CompressedTarSource.open(input.toPath(),output,requestId,args[4]);
            var source=new RandomAccessFile(expanded.path.toFile(),"r")) {
            if(source.length()>MAX_ARCHIVE || source.length()<1024 || source.length()%512!=0)throw new IOException("ArchiveReadFailed");
            var digest=MessageDigest.getInstance("SHA-256");var buffer=new byte[65536];int count;
            if(expanded.sourceHash==null)while((count=source.read(buffer))!=-1)digest.update(buffer,0,count);
            var hash=expanded.sourceHash==null?HexFormat.of().withUpperCase().formatHex(digest.digest()):expanded.sourceHash;
            if(!hash.equalsIgnoreCase(args[4]))throw new IOException("SourceChanged");
            result.put("sourceHash",hash);
            if(args[3].equals("list")) {
                int maximum=Integer.parseInt(args[5]);
                if(maximum<1 || maximum>MAX_ENTRIES)throw new IOException("InvalidEntryLimit");
                var listing=scan(source,maximum);var entries=new ArrayList<Map<String,Object>>();
                for(var entry:listing.entries()) {
                    var value=new LinkedHashMap<String,Object>();
                    value.put("index",entry.index());value.put("name",entry.name());value.put("size",entry.size());
                    value.put("compressedSize",expanded.sourceHash==null?entry.size():-1L);value.put("directory",entry.directory());
                    value.put("link",entry.unsupported());value.put("encrypted",false);value.put("nameUncertain",entry.name().indexOf('\ufffd')>=0);
                    value.put("modifiedUtcMillis",entry.modified());value.put("createdUtcMillis",null);value.put("accessedUtcMillis",null);
                    value.put("dosAttributes",null);entries.add(value);
                }
                result.put("entries",entries);result.put("status",listing.partial()?"partial":"complete");
                if(listing.partial())result.put("reason","EntryLimitReached");
            } else {
                long memberMaximum=Long.parseLong(args[6]);
                if(memberMaximum<1 || memberMaximum>MAX_MEMBER)throw new IOException("InvalidMemberLimit");
                if(args[3].equals("extract")) {
                    int index=index(args[5]);var listing=scan(source,index+1,expanded.sourceHash!=null);
                    if(listing.entries().size()<=index)throw new IOException("UnsupportedMember");
                    extract(source,listing.entries().get(index),memberMaximum,output,requestId,result);
                } else {
                    long totalMaximum=Long.parseLong(args[7]);
                    if(totalMaximum<1 || totalMaximum>MAX_MEMBER)throw new IOException("InvalidMemberLimit");
                    var parts=args[5].split(",",-1);var requested=new TreeSet<Integer>();
                    if(parts.length<1 || parts.length>256)throw new IOException("InvalidEntryLimit");
                    for(var part:parts)if(!requested.add(index(part)))throw new IOException("InvalidEntryLimit");
                    var listing=scan(source,requested.last()+1,expanded.sourceHash!=null);
                    var values=new ArrayList<Map<String,Object>>();long total=0;
                    for(int index:requested) {
                        var value=new LinkedHashMap<String,Object>();value.put("index",index);
                        try {
                            if(listing.entries().size()<=index)throw new IOException("UnsupportedMember");
                            var entry=listing.entries().get(index);long available=totalMaximum-total;
                            if(entry.size()>available)throw new IOException("ContentLimitReached");
                            extract(source,entry,Math.min(memberMaximum,Math.max(1,available)),output,requestId+"-"+index,value);
                            total+=entry.size();
                        } catch(Exception failure) {
                            Files.deleteIfExists(output.resolveSibling("member-"+requestId+"-"+index+".part"));
                            Files.deleteIfExists(output.resolveSibling("member-"+requestId+"-"+index+".bin"));
                            value.clear();value.put("index",index);value.put("status","failed");value.put("reason",reason(failure));
                        }
                        values.add(value);
                    }
                    result.put("entries",values);result.put("status","complete");
                }
            }
        } catch(Exception failure) {
            var hash=result.get("sourceHash");result.clear();result.put("protocol",1);result.put("requestId",requestId);result.put("terminal",true);
            if(hash!=null)result.put("sourceHash",hash);
            result.put("status","failed");result.put("reason",reason(failure));
        }
        var temporary=output.resolveSibling(output.getFileName()+".writing");
        try(var stream=Files.newOutputStream(temporary,StandardOpenOption.CREATE_NEW)) {new ObjectMapper().writeValue(stream,result);}
        Files.move(temporary,output,StandardCopyOption.ATOMIC_MOVE);
    }
    private static int index(String raw) throws IOException {
        try {int value=Integer.parseInt(raw);if(value>=0 && value<MAX_ENTRIES)return value;}
        catch(NumberFormatException invalid) {}
        throw new IOException("InvalidEntryLimit");
    }
    private static Listing scan(RandomAccessFile source,int maximum) throws IOException {
        return scan(source,maximum,false);
    }
    private static Listing scan(RandomAccessFile source,int maximum,boolean validateTail) throws IOException {
        var entries=new ArrayList<Entry>();var header=new byte[512];long position=0;int names=0,metadataBytes=0,metadataHeaders=0;
        Map<String,String> global=new LinkedHashMap<>(),pending=new LinkedHashMap<>();
        String longName=null;boolean longLink=false,pendingHeader=false,partial=false;
        while(position<=source.length()-512) {
            source.seek(position);source.readFully(header);
            if(zero(header)) {
                if(pendingHeader || position>source.length()-1024)throw new IOException("ArchiveReadFailed");
                source.readFully(header);if(!zero(header))throw new IOException("ArchiveReadFailed");
                while(source.getFilePointer()<source.length()) {source.readFully(header);if(!zero(header))throw new IOException("ArchiveReadFailed");}
                return new Listing(List.copyOf(entries),partial);
            }
            verifyChecksum(header);
            byte type=header[156];
            boolean ustar=Arrays.equals(Arrays.copyOfRange(header,257,263),new byte[]{'u','s','t','a','r',0}) &&
                header[263]=='0' && header[264]=='0';
            boolean gnu=Arrays.equals(Arrays.copyOfRange(header,257,265),new byte[]{'u','s','t','a','r',' ',' ',0});
            boolean old=true;for(int i=257;i<265;i++)old &= header[i]==0;
            if(!ustar && !gnu && !old)throw new IOException("ArchiveReadFailed");
            long size=octal(header,124,12),offset=position+512;
            if(type=='x' || type=='g' || type=='L' || type=='K') {
                if(old || ++metadataHeaders>1024 || size>1048576-metadataBytes)throw new IOException("ArchiveReadFailed");
                long end=memberEnd(source,offset,size);var data=new byte[(int)size];source.readFully(data);metadataBytes+=data.length;
                if(type=='g') {
                    if(pendingHeader)throw new IOException("ArchiveReadFailed");
                    global=TarExtendedHeaders.apply(global,TarExtendedHeaders.pax(data));
                } else {
                    pendingHeader=true;
                    if(type=='x') {
                        for(var entry:TarExtendedHeaders.pax(data).entrySet())
                            if(pending.putIfAbsent(entry.getKey(),entry.getValue())!=null || pending.size()>1024)throw new IOException("ArchiveReadFailed");
                    } else if(type=='L') {
                        if(longName!=null)throw new IOException("ArchiveReadFailed");
                        longName=TarExtendedHeaders.longName(data);
                    } else {
                        if(longLink)throw new IOException("ArchiveReadFailed");
                        TarExtendedHeaders.longName(data);longLink=true;
                    }
                }
                position=end;continue;
            }
            if(type!=0 && type!='0' && type!='1' && type!='2' && type!='3' && type!='4' && type!='5' && type!='6' && type!='7')
                throw new IOException("ArchiveReadFailed");
            if(longLink && type!='1' && type!='2')throw new IOException("ArchiveReadFailed");
            var values=TarExtendedHeaders.apply(global,pending);
            if(longName!=null && values.containsKey("path") && !values.get("path").equals(longName))throw new IOException("ArchiveReadFailed");
            String name;
            if(values.containsKey("path"))name=values.get("path");
            else if(longName!=null)name=longName;
            else {
                name=field(header,0,100);
                if(ustar) {var prefix=field(header,345,155);if(!prefix.isEmpty())name=prefix+"/"+name;}
            }
            name=TarExtendedHeaders.path(values,name);size=TarExtendedHeaders.size(values,size);
            long end=memberEnd(source,offset,size);
            if(partial || entries.size()>=maximum || name.length()>MAX_NAMES-names) {
                if(!validateTail)return new Listing(List.copyOf(entries),true);
                partial=true;
            } else {
                names+=name.length();
                boolean directory=type=='5' || (type==0 || type=='0') && name.endsWith("/");
                boolean unsupported=type!=0 && type!='0' && type!='5';
                entries.add(new Entry(entries.size(),name,size,offset,directory,unsupported,TarExtendedHeaders.modified(values,modified(header))));
            }
            pending.clear();longName=null;longLink=false;pendingHeader=false;position=end;
        }
        throw new IOException("ArchiveReadFailed");
    }
    private static long memberEnd(RandomAccessFile source,long offset,long size) throws IOException {
        long padded;
        try {padded=Math.multiplyExact(Math.floorDiv(Math.addExact(size,511),512),512);}
        catch(ArithmeticException invalid) {throw new IOException("CorruptMember");}
        if(size<0 || padded>source.length()-offset)throw new IOException("CorruptMember");
        return offset+padded;
    }
    private static boolean zero(byte[] data) {for(byte value:data)if(value!=0)return false;return true;}
    private static void verifyChecksum(byte[] header) throws IOException {
        long expected=octal(header,148,8),unsigned=0,signed=0;
        for(int i=0;i<header.length;i++) {unsigned+=i>=148 && i<156?32:header[i]&255;signed+=i>=148 && i<156?32:header[i];}
        if(expected!=unsigned && expected!=signed)throw new IOException("CorruptMember");
    }
    private static long octal(byte[] data,int offset,int length) throws IOException {
        int end=offset+length;while(offset<end && (data[offset]==0 || data[offset]==' '))offset++;
        long value=0;boolean ended=false;
        for(int i=offset;i<end;i++) {
            int current=data[i]&255;
            if(current==0 || current==' ') {ended=true;continue;}
            if(ended || current<'0' || current>'7' || value>(Long.MAX_VALUE-(current-'0'))/8)throw new IOException("ArchiveReadFailed");
            value=value*8+current-'0';
        }
        return value;
    }
    private static String field(byte[] data,int offset,int length) throws IOException {
        int end=offset;while(end<offset+length && data[end]!=0)end++;
        try {return StandardCharsets.UTF_8.newDecoder().onMalformedInput(CodingErrorAction.REPORT).onUnmappableCharacter(CodingErrorAction.REPORT)
            .decode(ByteBuffer.wrap(data,offset,end-offset)).toString();}
        catch(CharacterCodingException invalid) {throw new IOException("InvalidEntryName");}
    }
    private static Long modified(byte[] header) {
        boolean digits=false;for(int i=136;i<148;i++)digits |= header[i]>='0' && header[i]<='7';
        if(!digits)return null;
        try {long value=Math.multiplyExact(octal(header,136,12),1000);return value<=253402300799999L?value:null;}
        catch(IOException | ArithmeticException invalid) {return null;}
    }
    private static void extract(RandomAccessFile source,Entry entry,long maximum,Path output,String id,Map<String,Object> result) throws IOException {
        if(entry.directory() || entry.unsupported())throw new IOException("UnsupportedMember");
        if(entry.size()>maximum)throw new IOException("ContentLimitReached");
        var temporary=output.resolveSibling("member-"+id+".part");var destination=output.resolveSibling("member-"+id+".bin");
        source.seek(entry.offset());long remaining=entry.size();var buffer=new byte[65536];
        try(var target=Files.newOutputStream(temporary,StandardOpenOption.CREATE_NEW)) {
            while(remaining>0) {
                int count=source.read(buffer,0,(int)Math.min(buffer.length,remaining));
                if(count<0)throw new IOException("CorruptMember");
                target.write(buffer,0,count);remaining-=count;
            }
        }
        Files.move(temporary,destination,StandardCopyOption.ATOMIC_MOVE);
        result.put("status","complete");result.put("index",entry.index());result.put("name",entry.name());
        result.put("nameUncertain",entry.name().indexOf('\ufffd')>=0);result.put("size",entry.size());result.put("file",destination.getFileName().toString());
    }
    private static String reason(Exception failure) {
        var value=failure.getMessage();
        return Set.of("SourceChanged","InvalidEntryLimit","InvalidEntryName","InvalidMemberLimit","UnsupportedMember","ContentLimitReached","CorruptMember")
            .contains(value==null?"":value)?value:"ArchiveReadFailed";
    }
    private TarArchiveWorker() {}
}

