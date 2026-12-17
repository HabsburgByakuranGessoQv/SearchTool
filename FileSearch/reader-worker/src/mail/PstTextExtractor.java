import java.io.*;
import java.util.*;
import com.pff.*;
import org.apache.poi.EncryptedDocumentException;

/** Classic Unicode PST: bounded read-only message/contact properties. No attachments or rich-body fallback. */
final class PstTextExtractor {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    static final class LimitReached extends IOException {}
    private record Folder(PSTFolder value,int depth) {}
    private record Field(String kind,String text,String location) {}
    private final List<Field> fields=new ArrayList<>();
    private final Set<Long> visited=new HashSet<>();
    private int characters,folders,messages;
    private boolean uncertain;
    static boolean read(File source,Sink sink) throws Exception {
        var reader=new PstTextExtractor();
        try(var input=new BoundedPstInput(source)) {
            var file=new PSTFile(input);
            try {
                if(file.getPSTFileType()!=PSTFile.PST_TYPE_UNICODE ||
                    file.getEncryptionType()!=PSTFile.ENCRYPTION_TYPE_NONE &&
                    file.getEncryptionType()!=PSTFile.ENCRYPTION_TYPE_COMPRESSIBLE)
                    throw new IOException("Unsupported PST storage variant");
                if(file.getMessageStore().isPasswordProtected())throw new EncryptedDocumentException("Protected PST");
                reader.walk(file.getRootFolder());
                input.confirmBudget();
            } finally {file.close();}
        }
        // Nothing is published before traversal and close succeed. Field boundaries remain independent.
        for(var field:reader.fields)sink.emit(field.kind(),field.text(),field.location());
        return !reader.uncertain;
    }
    private void walk(PSTFolder root) throws Exception {
        var pending=new ArrayDeque<Folder>();pending.add(new Folder(root,0));
        while(!pending.isEmpty()) {
            var next=pending.removeFirst();var folder=next.value();
            if(next.depth()>64 || ++folders>1000)throw new LimitReached();
            long id=folder.getDescriptorNodeId();
            if(id<=0 || id>0xffffffffL || !visited.add(id)) {uncertain=true;continue;}
            String location="PST / 文件夹 NID "+Long.toHexString(id);
            // Search folders may duplicate other nodes. They are not treated as independent source messages.
            int type=folder.getFolderType();
            if(type<0 || type>1) {uncertain=true;continue;}
            property(folder,0x3001,65536,"pstFolder",location+" / 名称");
            int count=folder.getContentCount();
            if(count<0)throw new IOException("Invalid PST message count");
            if(count>10000-messages)throw new LimitReached();
            for(int index=0;index<count;index++) {
                PSTObject child;
                try {child=folder.getNextChild();}
                catch(PSTException | IOException | RuntimeException invalid) {uncertain=true;break;}
                if(child==null) {uncertain=true;break;}
                if(++messages>10000)throw new LimitReached();
                long messageId=child.getDescriptorNodeId();
                if(messageId<=0 || messageId>0xffffffffL || !visited.add(messageId)) {uncertain=true;continue;}
                if(!(child instanceof PSTMessage message)) {uncertain=true;continue;}
                // Do not rely on the library's lenient class-name decoding to identify a message.
                var messageClass=PstPropertyReader.read(message,0x001a,4096);
                if(messageClass.confirmed() && child instanceof PSTContact contact &&
                    (messageClass.value().equals("IPM.Contact") || messageClass.value().startsWith("IPM.Contact."))) {
                    String contactPrefix=location+" / 联系人 NID "+Long.toHexString(messageId);
                    uncertain |= !PstContactFields.read(contact,(text,label)->append("pstContact",text,contactPrefix+" / "+label));
                    continue;
                }
                if(!messageClass.confirmed() || !(messageClass.value().equals("IPM.Note") ||
                    messageClass.value().startsWith("IPM.Note."))) {uncertain=true;continue;}
                String prefix=location+" / 邮件 NID "+Long.toHexString(messageId);
                property(message,0x0037,65536,"pstMessage",prefix+" / 主题");
                property(message,0x0c1a,65536,"pstMessage",prefix+" / 发件人");
                property(message,0x0c1f,65536,"pstMessage",prefix+" / 发件地址");
                property(message,0x0e04,65536,"pstMessage",prefix+" / 收件人显示值");
                property(message,0x0e03,65536,"pstMessage",prefix+" / 抄送显示值");
                property(message,0x0e02,65536,"pstMessage",prefix+" / 密送显示值");
                uncertain |= !PstBodyFields.read(message,(text,format)->append("pstMessage",text,
                    prefix+" / "+format+"正文"));
            }
            if(!folder.hasSubfolders())continue;
            int children=folder.getSubFolderCount();
            if(children<0)throw new IOException("Invalid PST folder count");
            if(children>1000-folders-pending.size())throw new LimitReached();
            if(children==0)continue;
            var descendants=folder.getSubFolders();
            if(descendants.size()!=children)throw new IOException("PST folder count changed");
            for(var descendant:descendants)pending.addLast(new Folder(descendant,next.depth()+1));
        }
    }
    private void property(PSTObject source,int id,int bytes,String kind,String location) throws Exception {
        var value=PstPropertyReader.read(source,id,bytes);
        if(!value.confirmed()) {uncertain=true;return;}
        append(kind,value.value(),location);
    }
    private void append(String kind,String text,String location) throws LimitReached {
        if(text.isBlank())return;
        if(fields.size()>=10000 || text.length()+location.length()>1000000-characters)throw new LimitReached();
        characters+=text.length()+location.length();fields.add(new Field(kind,text,location));
    }
    private PstTextExtractor() {}
}
