import java.util.*;
import org.apache.poi.openxml4j.opc.TargetMode;
import org.apache.poi.xslf.usermodel.*;

/** Selects one declared notes part per slide; it never creates a notes page. */
final class PptxNotesExtractor {
    private static final String NOTES = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/notesSlide";
    interface Sink { void read(XSLFShape shape, String location) throws Exception; }

    static boolean read(XMLSlideShow show, Sink sink) throws Exception {
        var read = new HashSet<String>(); boolean complete = true; int page = 0;
        for (var slide : show.getSlides()) {
            if (++page > 10_000) return false;
            var references = slide.getPackagePart().getRelationshipsByType(NOTES);
            if (references.size() == 0) continue;
            if (references.size() != 1) { complete = false; continue; }
            var reference = references.iterator().next();
            if (reference.getTargetMode() == TargetMode.EXTERNAL) { complete = false; continue; }
            var related = slide.getRelationById(reference.getId());
            if (!(related instanceof XSLFNotes notes)) { complete = false; continue; }
            if (!read.add(notes.getPackagePart().getPartName().getName())) continue;
            for (var shape : notes.getShapes()) sink.read(shape, "第 " + page + " 张幻灯片，备注");
        }
        return complete;
    }
}

