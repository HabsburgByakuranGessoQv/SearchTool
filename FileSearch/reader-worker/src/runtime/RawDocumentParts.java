import java.io.*;
import java.util.*;

/** Raw stored XML parts are separate from extracted document text and never get page coordinates. */
final class RawDocumentParts {
    static boolean supports(String name) {
        String lower=name.toLowerCase(Locale.ROOT);
        return List.of(".docx",".docm",".dotx",".dotm",".xlsx",".xlsm",".xltx",".xltm",".xlsb",".pptx",".pptm",".potx",".potm",".ppsx",".ppsm",
            ".odt",".ott",".ods",".odp",".epub",".xps",".vsdx").stream().anyMatch(lower::endsWith);
    }
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    static final class LimitReached extends IOException {}
    private record Part(String text,String location) {}
    static void read(File file,Sink sink) throws Exception {
        if(file.length()>64L*1024*1024)throw new LimitReached();
        var parts=new ArrayList<Part>();int bytes=0,characters=0;
        try(var zip=GuardedZipSource.open(file.getPath())) {
            var entries=zip.getEntries();var names=new HashSet<String>();var selected=new ArrayList<String>();int count=0;
            while(entries.hasMoreElements()) {
                var entry=entries.nextElement();String name=entry.getName();
                if(++count>1000 || name==null || name.isEmpty() || name.length()>4096 || !names.add(name.toLowerCase(Locale.ROOT)))
                    throw new IOException("Ambiguous raw document part");
                if(entry.isDirectory())continue;
                if(name.startsWith("/") || name.indexOf('\\')>=0 || name.indexOf(0)>=0 ||
                    Arrays.stream(name.split("/",-1)).anyMatch(p->p.isEmpty() || p.equals(".") || p.equals("..")))
                    throw new IOException("Noncanonical raw document part");
                String lower=name.toLowerCase(Locale.ROOT);
                if(lower.endsWith(".xml") || lower.endsWith(".rels") || lower.endsWith(".vml") || name.equals("mimetype"))selected.add(name);
            }
            selected.sort(Comparator.naturalOrder());
            for(String name:selected) {
                var entry=zip.getEntry(name);
                if(entry==null || !entry.getName().equals(name))throw new IOException("Raw part identity changed");
                if(entry.getSize()>4*1024*1024)throw new LimitReached();
                byte[] raw;try(var input=zip.getInputStream(entry)) {raw=input.readNBytes(4*1024*1024+1);}
                if(raw.length>4*1024*1024 || raw.length>32*1024*1024-bytes)throw new LimitReached();bytes+=raw.length;
                var crc=new java.util.zip.CRC32();crc.update(raw);
                if(entry.getSize()!=raw.length || entry.getCrc()<0 || entry.getCrc()!=crc.getValue())
                    throw new IOException("Unconfirmed raw part integrity");
                String text;
                try {text=RawDocumentPartDecoder.decode(raw);}
                catch(java.nio.charset.CharacterCodingException unsupported) {continue;}
                catch(IOException unsupported) {continue;}
                if(text.isEmpty())continue;
                String location="压缩文档原始部件 / "+name;
                if(parts.size()>=1000 || text.length()+location.length()>1000000-characters)throw new LimitReached();
                characters+=text.length()+location.length();parts.add(new Part(text,location));
            }
        }
        for(var part:parts)sink.emit("rawDocumentPart",part.text(),part.location());
    }
    private RawDocumentParts() {}
}
