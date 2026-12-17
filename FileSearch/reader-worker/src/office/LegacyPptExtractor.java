import java.io.File;
import java.io.IOException;
import java.io.RandomAccessFile;
import java.util.Collections;
import java.util.IdentityHashMap;
import java.util.List;
import java.util.Set;
import org.apache.poi.hslf.usermodel.*;
import org.apache.poi.poifs.filesystem.POIFSFileSystem;

/** Reads bounded slide shapes; the host enforces process isolation. */
final class LegacyPptExtractor {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    static final class LimitReached extends IOException {}
    static final class State { boolean uncertainText, uncertainNotes, uncertainComments; int shapes, paragraphs; }

    static void read(File input,Sink sink,State state) throws Exception {
        boolean volume=input.getPath().regionMatches(true,0,"\\\\?\\Volume{",0,11);
        try (RandomAccessFile source=volume?new RandomAccessFile(input,"r"):null;
             POIFSFileSystem file=source==null?new POIFSFileSystem(input,true):new POIFSFileSystem(source.getChannel(),true,false)) {
            LegacyPptProtection.verify(file);
            try (HSLFSlideShow show=new HSLFSlideShow(file.getRoot())) {
                int page=0;
                for(HSLFSlide slide:show.getSlides()) {
                    if(page>=10000)throw new LimitReached();
                    String location="第 "+(++page)+" 张幻灯片"+(slide.isHidden()?"（隐藏）":"");
                    Set<HSLFTextParagraph> seen=Collections.newSetFromMap(new IdentityHashMap<>());
                    for(HSLFShape shape:slide.getShapes()) shape(shape,location,0,seen,sink,state,false);
                    for(var list:slide.getTextParagraphs())for(var paragraph:list) {
                        if(++state.paragraphs>10000)throw new LimitReached();
                        if(!seen.contains(paragraph) && !paragraph.toString().isBlank())state.uncertainText=true;
                    }
                }
                notes(show,sink,state);
                state.uncertainComments |= !LegacyPptCommentExtractor.read(show,sink::emit);
            }
        }
    }

    private static void notes(HSLFSlideShow show,Sink sink,State state) throws Exception {
        var byId=new java.util.HashMap<Integer,org.apache.poi.hslf.record.Notes>();
        var ambiguous=new java.util.HashSet<Integer>();
        var index=show.getDocumentRecord().getNotesSlideListWithText();
        if(index!=null) {
            var entries=index.getSlideAtomsSets();
            if(entries.length>10000)throw new LimitReached();
            for(var entry:entries) {
                int id=entry.getSlidePersistAtom().getSlideIdentifier();
                var target=show.getCoreRecordForSAS(entry);
                if(id<=0 || !(target instanceof org.apache.poi.hslf.record.Notes notes)) {
                    ambiguous.add(id);state.uncertainNotes=true;continue;
                }
                if(byId.putIfAbsent(id,notes)!=null) {ambiguous.add(id);state.uncertainNotes=true;}
            }
        }
        Set<HSLFNotes> visited=Collections.newSetFromMap(new IdentityHashMap<>());
        int page=0;
        for(var slide:show.getSlides()) {
            if(++page>10000)throw new LimitReached();
            if(!(slide.getSheetContainer() instanceof org.apache.poi.hslf.record.Slide record)) {
                state.uncertainNotes=true;continue;
            }
            int id=record.getSlideAtom().getNotesID();
            var notes=slide.getNotes();
            if(id==0) {if(notes!=null)state.uncertainNotes=true;continue;}
            if(id<0 || notes==null || byId.get(id)!=notes.getSheetContainer() || ambiguous.contains(id)) {
                state.uncertainNotes=true;continue;
            }
            if(!visited.add(notes))continue;
            String location="第 "+page+" 张幻灯片"+(slide.isHidden()?"（隐藏）":"")+"，备注";
            Set<HSLFTextParagraph> seen=Collections.newSetFromMap(new IdentityHashMap<>());
            for(var shape:notes.getShapes())shape(shape,location,0,seen,sink,state,true);
            for(var list:notes.getTextParagraphs())for(var paragraph:list) {
                if(++state.paragraphs>10000)throw new LimitReached();
                if(!seen.contains(paragraph) && !paragraph.toString().isBlank())state.uncertainNotes=true;
            }
        }
    }

    private static void shape(HSLFShape shape,String location,int depth,Set<HSLFTextParagraph> seen,Sink sink,State state,boolean notes) throws Exception {
        if(depth>32 || ++state.shapes>10000)throw new LimitReached();
        if(notes && shape instanceof HSLFSimpleShape simple) {
            var placeholder=simple.getPlaceholder();
            if(simple.isPlaceholder() && placeholder==null)state.uncertainNotes=true;
            if(simple.isPlaceholder() && placeholder==null || placeholder!=null && placeholder!=org.apache.poi.sl.usermodel.Placeholder.BODY &&
                placeholder!=org.apache.poi.sl.usermodel.Placeholder.VERTICAL_TEXT_BODY) {
                if(simple instanceof HSLFTextShape text)seen.addAll(text.getTextParagraphs());
                return;
            }
        }
        if(shape instanceof HSLFTable table) {
            if((long)table.getNumberOfRows()*table.getNumberOfColumns()>10000)throw new LimitReached();
            for(int row=0;row<table.getNumberOfRows();row++)for(int col=0;col<table.getNumberOfColumns();col++) {
                HSLFTableCell cell=table.getCell(row,col);
                if(cell!=null)paragraphs(cell,notes?"slideNoteTable":"slideTable",location+"，表格第 "+(row+1)+" 行，第 "+(col+1)+" 列",seen,sink);
            }
        } else if(shape instanceof HSLFGroupShape group) {
            for(HSLFShape child:group.getShapes())shape(child,location,depth+1,seen,sink,state,notes);
        } else if(shape instanceof HSLFTextShape text)paragraphs(text,notes?"slideNoteText":"slideText",location,seen,sink);
    }
    private static void paragraphs(HSLFTextShape shape,String kind,String location,Set<HSLFTextParagraph> seen,Sink sink) throws Exception {
        List<HSLFTextParagraph> paragraphs=shape.getTextParagraphs();
        for(int i=0;i<paragraphs.size();i++) {
            HSLFTextParagraph p=paragraphs.get(i);seen.add(p);
            String text=p.toString(),raw=HSLFTextParagraph.getRawText(List.of(p));
            // POI renders PPT soft line breaks (vertical tab) as spaces.
            // Restore only position-aligned breaks; keep POI's other conversions.
            if(raw.length()==text.length() && raw.indexOf('\u000b')>=0) {
                var restored=new StringBuilder(text);
                for(int n=0;n<raw.length();n++)
                    if(raw.charAt(n)=='\u000b' && text.charAt(n)==' ')restored.setCharAt(n,'\n');
                text=restored.toString();
            }
            if(raw.endsWith("\r") && text.endsWith("\n"))text=text.substring(0,text.length()-1);
            sink.emit(kind,text,location+(paragraphs.size()>1?"，第 "+(i+1)+" 段":""));
        }
    }
    private LegacyPptExtractor() {}
}
