import java.math.BigInteger;
import java.util.*;
import org.apache.poi.openxml4j.opc.TargetMode;
import org.apache.poi.xwpf.usermodel.*;
import org.w3c.dom.Node;

/** Reads anchored classic comments. Unreferenced, deleted, or ambiguous comments are not body text. */
final class DocxCommentExtractor {
    private static final String WORD = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static final String COMMENTS = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/comments";
    private static final String COMPATIBILITY = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    interface Sink { void read(XWPFComment comment, String label) throws Exception; }

    static boolean read(XWPFDocument document, List<Node> roots, Sink sink) throws Exception {
        var referenced = new LinkedHashSet<String>();
        var notes = new HashSet<String>();
        var pending = new ArrayDeque<Node>();
        int enqueued = 0; boolean complete = true;
        for (var index = roots.size() - 1; index >= 0; index--) {
            if (++enqueued > 1_000_000) return false;
            pending.addFirst(roots.get(index));
        }
        while (!pending.isEmpty()) {
            var node = pending.removeFirst();
            var name = node.getLocalName();
            boolean word = WORD.equals(node.getNamespaceURI());
            if (word && Set.of("del", "moveFrom", "object", "drawing", "pict").contains(name)) continue;
            if (COMPATIBILITY.equals(node.getNamespaceURI()) && "AlternateContent".equals(name)) { complete = false; continue; }
            if (word && ("commentReference".equals(name) || "commentRangeStart".equals(name))) {
                var attribute = node.getAttributes().getNamedItemNS(WORD, "id");
                var id = attribute == null ? null : id(attribute.getNodeValue());
                if (id == null) complete = false;
                else { referenced.add(id); if (referenced.size() > 10_000) return false; }
            } else if (word && ("footnoteReference".equals(name) || "endnoteReference".equals(name))) {
                var attribute = node.getAttributes().getNamedItemNS(WORD, "id");
                var id = attribute == null ? null : id(attribute.getNodeValue());
                if (id == null) complete = false;
                else if (notes.add(name + ":" + id)) {
                    if (notes.size() > 10_000) return false;
                    try {
                        int value = new BigInteger(id).intValueExact();
                        var note = "footnoteReference".equals(name) ? document.getFootnoteByID(value) : document.getEndnoteByID(value);
                        if (note == null) complete = false;
                        else { if (++enqueued > 1_000_000) return false; pending.addFirst(note.getCTFtnEdn().getDomNode()); }
                    } catch (ArithmeticException invalid) { complete = false; }
                }
            }
            for (var child = node.getLastChild(); child != null; child = child.getPreviousSibling()) {
                if (++enqueued > 1_000_000) return false;
                pending.addFirst(child);
            }
        }
        var relationships = document.getPackagePart().getRelationshipsByType(COMMENTS);
        if (relationships.size() == 0) return complete && referenced.isEmpty();
        if (relationships.size() != 1) return false;
        var relationship = relationships.iterator().next();
        if (relationship.getTargetMode() == TargetMode.EXTERNAL) return false;
        var related = document.getRelationById(relationship.getId());
        if (!(related instanceof XWPFComments part) || part.getComments().size() > 10_000) return false;
        var comments = new HashMap<String,XWPFComment>(); var ambiguous = new HashSet<String>();
        for (var comment : part.getComments()) {
            var id = id(comment.getId());
            if (id == null) { complete = false; continue; }
            if (comments.putIfAbsent(id, comment) != null) { ambiguous.add(id); complete = false; }
        }
        for (var id : referenced) {
            var comment = comments.get(id);
            if (comment == null || ambiguous.contains(id)) { complete = false; continue; }
            sink.read(comment, "传统批注 " + id);
        }
        return complete;
    }
    private static String id(String value) {
        return value != null && value.length() <= 80 && value.matches("[0-9]+") ? new BigInteger(value).toString() : null;
    }
}

