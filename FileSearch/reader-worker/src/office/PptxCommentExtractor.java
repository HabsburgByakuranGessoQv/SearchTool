import java.util.*;
import org.apache.poi.openxml4j.opc.TargetMode;
import org.apache.poi.xslf.usermodel.*;

/** Classic slide comments, isolated from authors, modern threads, and visible slide text. */
final class PptxCommentExtractor {
    private static final String COMMENTS = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/comments";
    interface Sink { void emit(String kind, String text, String location) throws Exception; }

    static boolean read(XMLSlideShow show, Sink sink) throws Exception {
        boolean complete = true; int page = 0, count = 0;
        for (var slide : show.getSlides()) {
            if (++page > 10_000) return false;
            var relationships = slide.getPackagePart().getRelationshipsByType(COMMENTS);
            if (relationships.size() == 0) continue;
            if (relationships.size() != 1) { complete = false; continue; }
            var relationship = relationships.iterator().next();
            if (relationship.getTargetMode() == TargetMode.EXTERNAL) { complete = false; continue; }
            var related = slide.getRelationById(relationship.getId());
            if (!(related instanceof XSLFComments part) || part.getNumberOfComments() > 10_000 - count) {
                complete = false; continue;
            }
            count += part.getNumberOfComments();
            var comments = new LinkedHashMap<String,String>(); var ambiguous = new HashSet<String>();
            for (var comment : part.getCTCommentsList().getCmList()) {
                if (comment.xgetAuthorId() == null || comment.xgetIdx() == null ||
                    comment.getAuthorId() < 0 || comment.getAuthorId() > 0xffff_ffffL ||
                    comment.getIdx() < 0 || comment.getIdx() > 0xffff_ffffL || comment.getText() == null) {
                    complete = false; continue;
                }
                var key = comment.getAuthorId() + ":" + comment.getIdx();
                if (comments.putIfAbsent(key, comment.getText()) != null) { ambiguous.add(key); complete = false; }
            }
            for (var comment : comments.entrySet()) {
                if (ambiguous.contains(comment.getKey())) continue;
                sink.emit("slideComment", comment.getValue(), "第 " + page + " 张幻灯片，传统批注 " + comment.getKey());
            }
        }
        return complete;
    }
}

