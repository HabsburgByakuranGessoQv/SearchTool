import java.io.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;
import com.fasterxml.jackson.databind.ObjectMapper;

/** Stable mailbox attachment identity: (original message ordinal - 1) * 256 + physical MIME position. */
public final class MboxAttachmentWorker {
    private static final int MAX_INDEX=10000*256,MAX_ENTRIES=10000,MAX_NAMES=1000000;
    private static final long MAX_BYTES=128L*1024*1024;
    public static void main(String[] args) throws Exception {
        OfflineNetworkGuard.requireInstalled();
        if((args.length!=7 && args.length!=8) || !args[2].matches("[a-f0-9]{32}") || !args[4].matches("[A-Fa-f0-9]{64}") ||
            !Set.of("list","extract","batch").contains(args[3]) || args[3].equals("batch")!=(args.length==8))throw new IllegalArgumentException("Invalid request");
        var input=Path.of(args[0]);var output=Path.of(args[1]);var id=args[2];boolean batch=args[3].equals("batch");
        if(!output.getFileName().toString().equals("result-"+id+".json"))throw new IllegalArgumentException("Invalid output name");
        var selected=new TreeSet<Integer>();
        if(args[3].equals("list")) {if(!args[5].equals("-1"))throw new IllegalArgumentException("Invalid list");}
        else {
            var parts=args[5].split(",",-1);
            if(parts.length<1 || parts.length>(batch?256:1))throw new IllegalArgumentException("Invalid parts");
            for(var part:parts) {int value=Integer.parseInt(part);if(value<0 || value>=MAX_INDEX || !selected.add(value))throw new IllegalArgumentException("Invalid part");}
        }
        long maximum=Long.parseLong(args[6]),totalMaximum=batch?Long.parseLong(args[7]):MAX_BYTES;
        if(maximum<1 || maximum>MAX_BYTES || totalMaximum<1 || totalMaximum>MAX_BYTES)throw new IllegalArgumentException("Invalid limits");
        var result=new LinkedHashMap<String,Object>();result.put("protocol",1);result.put("requestId",id);result.put("terminal",true);
        var owned=new ArrayList<Path>();
        try {
            if(Files.size(input)>MAX_BYTES || !hash(input).equalsIgnoreCase(args[4]))throw new IOException("SourceChanged");
            var inventory=new Inventory(output,id,selected,maximum,totalMaximum,batch,owned);
            boolean framed;
            try {framed=MboxExtractor.readMessages(input.toFile(),inventory::read);}
            catch(MboxExtractor.LimitReached limit) {framed=false;}
            inventory.partial|=!framed;
            if(!hash(input).equalsIgnoreCase(args[4]) || !inventory.extracted.equals(selected))throw new IOException("Unconfirmed attachment");
            for(int index:selected) {
                var temporary=inventory.part(index); var destination=inventory.file(index);
                Files.move(temporary,destination,StandardCopyOption.ATOMIC_MOVE);owned.add(destination);
            }
            result.put("sourceHash",args[4].toUpperCase(Locale.ROOT));result.put("entries",inventory.entries);
            result.put("status",inventory.partial?"partial":"complete");
            if(inventory.partial)result.put("reason","PartialInventory");
            if(!batch && !selected.isEmpty())result.put("file",inventory.file(selected.first()).getFileName().toString());
        } catch(Exception failure) {
            for(var path:owned)try {Files.deleteIfExists(path);}catch(IOException retained) {}
            result.put("status","failed");result.put("reason","MailAttachmentReadFailed");
        }
        var temporary=output.resolveSibling(output.getFileName()+".writing");
        try(var target=Files.newOutputStream(temporary,StandardOpenOption.CREATE_NEW)) {new ObjectMapper().writeValue(target,result);}
        Files.move(temporary,output,StandardCopyOption.ATOMIC_MOVE);
    }
    private static final class Inventory {
        final List<Map<String,Object>> entries=new ArrayList<>();
        final Path output;final String id;final Set<Integer> selected,extracted=new HashSet<>();
        final long maximum,totalMaximum;final boolean batch;final List<Path> owned;
        int names;long bytes,selectedBytes;boolean partial;
        Inventory(Path output,String id,Set<Integer> selected,long maximum,long totalMaximum,boolean batch,List<Path> owned) {
            this.output=output;this.id=id;this.selected=selected;this.maximum=maximum;this.totalMaximum=totalMaximum;this.batch=batch;this.owned=owned;
        }
        boolean read(int message,byte[] source) throws Exception {
            MboxAttachmentReader.Message parsed;
            try {parsed=MboxAttachmentReader.read(source,maximum);}
            catch(Exception malformed) {partial=true;return true;}
            partial|=parsed.partial();
            for(var attachment:parsed.attachments()) {
                int index=(message-1)*256+attachment.part();
                if(index<0 || index>=MAX_INDEX)throw new IOException("Invalid ordinal");
                var name="第 "+message+" 封邮件 / "+attachment.name();long size=attachment.bytes().length;
                if(name.length()>32767) {partial=true;continue;}
                if(entries.size()>=MAX_ENTRIES || name.length()>MAX_NAMES-names || size>MAX_BYTES-bytes) {partial=true;return false;}
                boolean chosen=selected.contains(index);
                if(chosen) {
                    if(size>totalMaximum-selectedBytes)throw new IOException("Selected byte limit");
                    var temporary=part(index);
                    try(var target=Files.newOutputStream(temporary,StandardOpenOption.CREATE_NEW)) {
                        owned.add(temporary);target.write(attachment.bytes());
                    }
                    selectedBytes+=size;extracted.add(index);
                }
                var entry=new LinkedHashMap<String,Object>();entry.put("index",index);entry.put("name",name);entry.put("size",size);
                if(chosen && batch)entry.put("file",file(index).getFileName().toString());
                entries.add(entry);names+=name.length();bytes+=size;
            }
            return true;
        }
        Path part(int index) {return output.resolveSibling("attachment-"+id+(batch?"-"+index:"")+".part");}
        Path file(int index) {return output.resolveSibling("attachment-"+id+(batch?"-"+index:"")+".bin");}
    }
    private static String hash(Path path) throws Exception {
        var digest=MessageDigest.getInstance("SHA-256");var buffer=new byte[65536];int count;
        try(var input=Files.newInputStream(path)) {while((count=input.read(buffer))!=-1)digest.update(buffer,0,count);}
        return HexFormat.of().withUpperCase().formatHex(digest.digest());
    }
    private MboxAttachmentWorker() {}
}
