import java.io.*;
import java.util.*;
import com.pff.*;
import org.apache.poi.EncryptedDocumentException;

/** Independently bounded attachment traversal. It never follows external file references or embedded objects. */
final class PstAttachmentReader {
    interface Sink { boolean read(int ordinal,long nodeId,PSTMessage message) throws Exception; }
    private record Folder(PSTFolder folder,int depth) {}
    static void read(File source,Sink sink) throws Exception {
        try(var input=new BoundedPstInput(source)) {
            var file=new PSTFile(input);
            try {
                if(file.getPSTFileType()!=PSTFile.PST_TYPE_UNICODE ||
                    file.getEncryptionType()!=PSTFile.ENCRYPTION_TYPE_NONE &&
                    file.getEncryptionType()!=PSTFile.ENCRYPTION_TYPE_COMPRESSIBLE)throw new IOException("Unsupported PST storage");
                if(file.getMessageStore().isPasswordProtected())throw new EncryptedDocumentException("Protected PST");
                walk(file.getRootFolder(),sink);input.confirmBudget();
            } finally {file.close();}
        }
    }
    private static void walk(PSTFolder root,Sink sink) throws Exception {
        var pending=new ArrayDeque<Folder>();pending.add(new Folder(root,0));
        var visited=new HashSet<Long>();int folders=0,items=0,messages=0;
        while(!pending.isEmpty()) {
            var next=pending.removeFirst();var folder=next.folder();
            if(next.depth()>64 || ++folders>1000)throw new IOException("PST folder budget");
            long id=folder.getDescriptorNodeId();
            if(id<=0 || id>0xffffffffL || !visited.add(id))throw new IOException("Ambiguous PST folder identity");
            int type=folder.getFolderType();if(type<0 || type>1)continue;
            int count=folder.getContentCount();
            if(count<0 || count>10000-items)throw new IOException("PST item budget");
            for(int index=0;index<count;index++) {
                var child=folder.getNextChild();
                if(child==null)throw new IOException("Incomplete PST folder inventory");
                items++;long node=child.getDescriptorNodeId();
                if(node<=0 || node>0xffffffffL || !visited.add(node))throw new IOException("Ambiguous PST item identity");
                if(!(child instanceof PSTMessage message))continue;
                var kind=PstPropertyReader.read(message,0x001a,4096);
                if(!kind.confirmed())throw new IOException("Unconfirmed PST item class");
                if(!(kind.value().equals("IPM.Note") || kind.value().startsWith("IPM.Note.")))continue;
                if(!sink.read(++messages,node,message))return;
            }
            if(!folder.hasSubfolders())continue;
            int countFolders=folder.getSubFolderCount();
            if(countFolders<0 || countFolders>1000-folders-pending.size())throw new IOException("PST folder budget");
            var children=folder.getSubFolders();
            if(children.size()!=countFolders)throw new IOException("PST folder inventory changed");
            for(var child:children)pending.addLast(new Folder(child,next.depth()+1));
        }
    }
    static String name(PSTAttachment attachment) throws Exception {
        var value=PstPropertyReader.read(attachment,0x3707,65536);
        if(!value.confirmed())throw new IOException("Unconfirmed attachment name");
        if(value.value().isEmpty())value=PstPropertyReader.read(attachment,0x3704,65536);
        String name=value.value();
        if(!value.confirmed() || name.isBlank() || name.length()>32000 || name.equals(".") || name.equals("..") ||
            name.indexOf('/')>=0 || name.indexOf('\\')>=0 || name.chars().anyMatch(c->c<32 || c==127))
            throw new IOException("Unsupported attachment name");
        return name;
    }
    private PstAttachmentReader() {}
}
