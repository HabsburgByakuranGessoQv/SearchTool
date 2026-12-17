import java.util.*;
import org.apache.poi.hwpf.HWPFDocument;
import org.apache.poi.hwpf.usermodel.Range;
import org.apache.poi.hwpf.usermodel.Notes;

/** Confirmed automatic references only; custom/unread references remain explicitly partial. */
final class LegacyDocNoteExtractor {
    interface Sink { void read(Range range,String location) throws Exception; }
    record Note(int index,int start,int end) {}
    record Selection(List<Note> notes,boolean complete) {}

    static boolean read(HWPFDocument doc,Set<Integer> visibleAnchors,Sink sink) throws Exception {
        var main=doc.getRange();
        var footnotes=doc.getFootnotes(); var endnotes=doc.getEndnotes();
        if(footnotes.getNotesCount()<0 || endnotes.getNotesCount()<0 ||
            (long)footnotes.getNotesCount()+endnotes.getNotesCount()>10000)return false;
        var unique=new HashSet<>(visibleAnchors); var seen=new HashSet<Integer>();
        try {
            for(var notes:List.of(footnotes,endnotes))
                for(int i=0;i<notes.getNotesCount();i++) {
                    int anchor=notes.getNoteAnchorPosition(i);
                    if(!seen.add(anchor))unique.remove(anchor);
                }
        } catch(RuntimeException invalidTable) {return false;}
        boolean complete=read(doc,footnotes,doc.getFootnoteRange(),"已保存脚注",main,unique,sink);
        return read(doc,endnotes,doc.getEndnoteRange(),"已保存尾注",main,unique,sink) && complete;
    }
    private static boolean read(HWPFDocument doc,Notes notes,Range range,String label,Range main,
        Set<Integer> visibleAnchors,Sink sink) throws Exception {
        int count=notes.getNotesCount();
        int[] anchors=new int[count], starts=new int[count], ends=new int[count];
        try {
            for(int i=0;i<count;i++) {
                anchors[i]=notes.getNoteAnchorPosition(i);
                starts[i]=notes.getNoteTextStartOffset(i); ends[i]=notes.getNoteTextEndOffset(i);
            }
        } catch(RuntimeException invalidTable) {return false;}
        var selected=select(anchors,starts,ends,visibleAnchors,main.getStartOffset(),main.getEndOffset(),
            range.getStartOffset(),range.getEndOffset());
        for(var note:selected.notes())sink.read(new Range(note.start(),note.end(),doc),label+" "+(note.index()+1));
        return selected.complete();
    }
    static Selection select(int[] anchors,int[] starts,int[] ends,Set<Integer> visibleAnchors,
        int mainStart,int mainEnd,int noteStart,int noteEnd) {
        if(anchors==null || starts==null || ends==null || visibleAnchors==null || anchors.length>10000 ||
            starts.length!=anchors.length || ends.length!=anchors.length || mainStart<0 || mainEnd<mainStart ||
            noteStart<0 || noteEnd<noteStart)return new Selection(List.of(),false);
        var occurrences=new HashMap<Integer,Integer>();
        for(int anchor:anchors)occurrences.merge(anchor,1,Integer::sum);
        var notes=new ArrayList<Note>(); var spans=new ArrayList<Note>(); boolean complete=true;
        for(int i=0;i<anchors.length;i++) {
            int anchor=anchors[i], from=starts[i], through=ends[i];
            if(from<0 || through<from || through>noteEnd-noteStart)return new Selection(List.of(),false);
            var note=new Note(i,noteStart+from,noteStart+through);
            if(from!=through)spans.add(note);
            if(anchor<mainStart || anchor>=mainEnd || occurrences.get(anchor)!=1 || !visibleAnchors.contains(anchor))
                {complete=false;continue;}
            if(from!=through)notes.add(note);
        }
        var sorted=spans; sorted.sort(Comparator.comparingInt(Note::start));
        int previous=noteStart;
        for(var note:sorted) {
            if(note.start()<previous)return new Selection(List.of(),false);
            previous=note.end();
        }
        return new Selection(List.copyOf(notes),complete);
    }
    private LegacyDocNoteExtractor() {}
}

