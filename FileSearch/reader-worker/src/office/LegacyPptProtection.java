import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.util.HashSet;
import org.apache.poi.EncryptedDocumentException;
import org.apache.poi.poifs.filesystem.DirectoryNode;
import org.apache.poi.poifs.filesystem.DocumentEntry;
import org.apache.poi.poifs.filesystem.POIFSFileSystem;

/** Reject uncertain or protected containers before the slideshow parser opens them. */
final class LegacyPptProtection {
    static void verify(POIFSFileSystem file) throws IOException {
        DirectoryNode root=file.getRoot();
        boolean packageData=root.hasEntry("EncryptedPackage"), packageInfo=root.hasEntry("EncryptionInfo");
        if(packageData && packageInfo) throw new EncryptedDocumentException("PasswordRequired");
        if(packageData || packageInfo) throw new IOException("Incomplete encryption metadata");
        if(!root.hasEntry("Current User") || !root.hasEntry("PowerPoint Document")) throw new IOException("PowerPoint streams missing");
        if(!(root.getEntry("Current User") instanceof DocumentEntry user) || !(root.getEntry("PowerPoint Document") instanceof DocumentEntry document))
            throw new IOException("PowerPoint stream is not a document");
        if(user.getSize()<28 || user.getSize()>131072) throw new IOException("Invalid Current User size");
        byte[] header;
        try(InputStream input=root.createDocumentInputStream("Current User")) { header=input.readNBytes(28); }
        if(header.length!=28 || u16(header,0)!=0 || u16(header,2)!=0x0ff6 || u32(header,8)!=20 ||
           u16(header,20)>255 || u16(header,22)!=0x03f4 || (header[24]&255)!=3 || header[25]!=0)
            throw new IOException("Invalid Current User header");
        long recordLength=u32(header,4), token=u32(header,12), offset=u32(header,16);
        if(recordLength<24L+u16(header,20) || recordLength+8>user.getSize()) throw new IOException("Truncated Current User record");
        if(token==0xf3d1c4dfL) throw new EncryptedDocumentException("PasswordRequired");
        if(token!=0xe391c05fL || offset==0) throw new IOException("Unknown protection token or edit offset");
        long inspectedBytes=0;
        HashSet<Long> knownOffsets=new HashSet<>();
        for(int edits=0;offset!=0;edits++) {
            if(edits>=4096 || offset<8 || offset>document.getSize()-36L || (inspectedBytes+=offset+36)>256L*1024*1024)
                throw new IOException("Invalid or excessive user edits");
            byte[] edit;
            try(InputStream input=root.createDocumentInputStream("PowerPoint Document")) { input.skipNBytes(offset);edit=input.readNBytes(36); }
            if(edit.length!=36) throw new EOFException("Incomplete user edit");
            long editLength=u32(edit,4), previous=u32(edit,16), directory=u32(edit,20);
            if(u16(edit,0)!=0 || u16(edit,2)!=0x0ff5 || (editLength!=28 && editLength!=32) ||
               offset+8+editLength>document.getSize() || (edit[14]&255)!=0 || (edit[15]&255)!=3 ||
               previous>=offset || directory<=previous || directory>=offset || u32(edit,24)!=1)
                throw new IOException("Invalid user edit");
            if(editLength==32) throw new EncryptedDocumentException("PasswordRequired");
            byte[] directoryHeader;
            if((inspectedBytes+=directory+8)>256L*1024*1024) throw new IOException("PowerPoint directory read limit");
            try(InputStream input=root.createDocumentInputStream("PowerPoint Document")) { input.skipNBytes(directory);directoryHeader=input.readNBytes(8); }
            if(directoryHeader.length!=8 || u16(directoryHeader,0)!=0 ||
               (u16(directoryHeader,2)!=0x1771 && u16(directoryHeader,2)!=0x1772)) throw new IOException("Invalid persist directory");
            long length=u32(directoryHeader,4);
            if(length<8 || length>99992 || directory+8+length>offset || (inspectedBytes+=directory+8+length)>256L*1024*1024)
                throw new IOException("Invalid persist directory length");
            byte[] entries;
            try(InputStream input=root.createDocumentInputStream("PowerPoint Document")) { input.skipNBytes(directory+8);entries=input.readNBytes((int)length); }
            if(entries.length!=length) throw new EOFException("Incomplete persist directory");
            knownOffsets.add(offset);knownOffsets.add(directory);
            for(int p=0;p<entries.length;) {
                if(entries.length-p<4) throw new IOException("Truncated persist directory entry");
                long info=u32(entries,p);p+=4;
                int first=(int)(info&0xfffff), count=(int)(info>>>20);
                if(first==0 || count==0 || first+count-1>0xfffff || count>(entries.length-p)/4)
                    throw new IOException("Invalid persist directory entry");
                for(int i=0;i<count;i++,p+=4) {
                    long target=u32(entries,p);
                    if(target<previous || target>=directory) throw new IOException("Invalid persist object offset");
                    knownOffsets.add(target);
                    if(knownOffsets.size()>1_000_000) throw new IOException("PowerPoint offset limit");
                }
            }
            if(previous!=0 && knownOffsets.contains(previous)) throw new IOException("Ambiguous previous edit");
            offset=previous;
        }
    }
    private static int u16(byte[] b,int p) { return (b[p]&255)|((b[p+1]&255)<<8); }
    private static long u32(byte[] b,int p) { return Integer.toUnsignedLong(u16(b,p)|(u16(b,p+2)<<16)); }
    private LegacyPptProtection() {}
}
