import java.io.File;
import java.io.RandomAccessFile;
import java.io.IOException;
import java.util.HashSet;
import java.util.Set;
import java.util.function.IntConsumer;
import org.apache.poi.hwpf.HWPFDocument;
import org.apache.poi.hwpf.usermodel.Paragraph;
import org.apache.poi.hwpf.usermodel.Range;
import org.apache.poi.poifs.filesystem.POIFSFileSystem;

/** Reads main paragraphs, declared header/footer stories and confirmed note references; the caller owns limits and isolation. */
final class LegacyDocExtractor {
    interface Sink { void emit(String kind, String text, String location) throws Exception; }
    static void read(File input, Sink sink) throws Exception {
        read(input,sink,new FieldState());
    }
    static void read(File input, Sink sink, FieldState fields) throws Exception {
        boolean volume=input.getPath().regionMatches(true,0,"\\\\?\\Volume{",0,11);
        try (RandomAccessFile source=volume?new RandomAccessFile(input,"r"):null;
             POIFSFileSystem file=source==null?new POIFSFileSystem(input,true):new POIFSFileSystem(source.getChannel(),true,false)) {
            LegacyDocProtection.verify(file);
            try (HWPFDocument doc=new HWPFDocument(file.getRoot())) {
                Range main=doc.getRange();
                Set<Integer> anchors=new HashSet<>();
                for (int i=0;i<main.numParagraphs();i++) {
                    Paragraph paragraph=main.getParagraph(i);
                    String text=paragraph.text(), location="第 "+(i+1)+" 段";
                    emitParagraph(text,paragraph.isInTable()?"table":"body",location,fields,sink,index->{
                        if(anchors.size()>=10000) {fields.uncertainNotes=true;return;}
                        int position=paragraph.getStartOffset()+index;
                        if(visibleReference(paragraph,position,fields))anchors.add(position);
                    });
                }
                if (fields.depth!=0) throw new IOException("Unclosed field");
                int[] paragraphs={0};
                boolean storiesComplete=LegacyDocStoryExtractor.read(doc,(range,location)->{
                    if(!emitStory(range,location,fields,paragraphs,sink))fields.uncertainStories=true;
                });
                fields.uncertainStories |= !storiesComplete;
                int[] noteParagraphs={0};
                boolean notesComplete=LegacyDocNoteExtractor.read(doc,anchors,(range,location)->{
                    if(!emitStory(range,location,fields,noteParagraphs,sink))fields.uncertainNotes=true;
                });
                fields.uncertainNotes |= !notesComplete;
            }
        }
    }
    private static boolean visibleReference(Paragraph paragraph,int position,FieldState state) {
        try {
            for(int i=0;i<paragraph.numCharacterRuns();i++) {
                if(++state.noteRuns>100000) {state.uncertainNotes=true;return false;}
                var run=paragraph.getCharacterRun(i);
                if(position>=run.getStartOffset() && position<run.getEndOffset())
                    return !run.isMarkedDeleted() && !run.isVanished() && !run.isFldVanished();
            }
        } catch(RuntimeException invalidRun) {state.uncertainNotes=true;return false;}
        state.uncertainNotes=true; return false;
    }
    private static boolean emitStory(Range range,String location,FieldState parent,int[] paragraphs,Sink sink) throws Exception {
        FieldState local=new FieldState();
        for(int i=0;i<range.numParagraphs();i++) {
            if(++paragraphs[0]>10000)return false;
            var paragraph=range.getParagraph(i);
            var text=paragraph.text();
            int from=Math.max(range.getStartOffset(),paragraph.getStartOffset())-paragraph.getStartOffset();
            int through=Math.min(range.getEndOffset(),paragraph.getEndOffset())-paragraph.getStartOffset();
            if(from<0 || through<from || through>text.length())throw new IOException("Invalid story paragraph bounds");
            emitParagraph(text.substring(from,through),paragraph.isInTable()?"storyTable":"storyText",
                location+"，第 "+(i+1)+" 段",local,sink);
        }
        if(local.depth!=0)throw new IOException("Unclosed story field");
        parent.uncertainLineBreak |= local.uncertainLineBreak;
        return true;
    }
    static final class FieldState {
        final boolean[] result=new boolean[64];
        int depth, instructions, noteRuns;
        boolean uncertainLineBreak, uncertainStories, uncertainNotes;
    }
    static void emitParagraph(String text,String kind,String location,FieldState state,Sink sink) throws Exception {
        emitParagraph(text,kind,location,state,sink,null);
    }
    static void emitParagraph(String text,String kind,String location,FieldState state,Sink sink,IntConsumer noteReference) throws Exception {
        StringBuilder visible=new StringBuilder();
        int start=state.instructions==0?0:-1;
        for (int i=0;i<text.length();i++) {
            char c=text.charAt(i);
            if (c=='\u0013') {
                if (state.instructions==0 && i>start) visible.append(text,start,i);
                if (state.depth==state.result.length) throw new IOException("Field nesting limit");
                state.result[state.depth++]=false; state.instructions++; start=-1;
            } else if (c=='\u0014') {
                if (state.depth==0 || state.result[state.depth-1]) throw new IOException("Unexpected field separator");
                state.result[state.depth-1]=true; state.instructions--;
                start=state.instructions==0?i+1:-1;
            } else if (c=='\u0015') {
                if (state.depth==0) throw new IOException("Unexpected field end");
                if (state.instructions==0 && i>start) visible.append(text,start,i);
                if (!state.result[--state.depth]) state.instructions--;
                start=state.instructions==0?i+1:-1;
            } else if (state.instructions!=0 && (c=='\r' || c=='\u0007' || c=='\u000b' || c=='\u000c' || c=='\u000e')) {
                if (c=='\u000b' && !visible.isEmpty()) state.uncertainLineBreak=true;
                if (!visible.isEmpty()) { sink.emit(kind,visible.toString(),location); visible.setLength(0); }
            } else if (state.instructions==0 && c<32 && c!='\t' && c!='\n') {
                if (c=='\u0002' && noteReference!=null) noteReference.accept(i);
                if (c=='\u000b') state.uncertainLineBreak=true;
                if (i>start) visible.append(text,start,i);
                if (!visible.isEmpty()) { sink.emit(kind,visible.toString(),location); visible.setLength(0); }
                start=i+1;
            }
        }
        if (state.instructions==0 && start<text.length()) visible.append(text,start,text.length());
        if (!visible.isEmpty()) sink.emit(kind,visible.toString(),location);
    }
    private LegacyDocExtractor() {}
}
