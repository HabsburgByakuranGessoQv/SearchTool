import java.util.*;
import org.apache.poi.xwpf.usermodel.*;
import org.apache.poi.openxml4j.opc.TargetMode;
import org.w3c.dom.Node;

/** Reads declared header/footer stories once, without guessing displayed page numbers. */
final class DocxStoryExtractor {
    private static final String WORD = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static final String REL = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static final int MAX_SECTIONS = 10_000;
    interface Sink { void read(XWPFHeaderFooter story, String label) throws Exception; }

    static boolean read(XWPFDocument document, Sink sink) throws Exception {
        var sections = new ArrayList<Node>();
        for (var paragraph : document.getParagraphs()) {
            var p = paragraph.getCTP();
            if (p.isSetPPr() && p.getPPr().isSetSectPr()) {
                if (sections.size() >= MAX_SECTIONS) return false;
                sections.add(p.getPPr().getSectPr().getDomNode());
            }
        }
        var body = document.getDocument().getBody();
        if (body.isSetSectPr()) {
            if (sections.size() >= MAX_SECTIONS) return false;
            sections.add(body.getSectPr().getDomNode());
        }
        var read = new HashSet<String>();
        boolean complete = true; int section = 0;
        for (var properties : sections) {
            section++;
            // A malformed duplicate is ambiguous. Do not select either target.
            var declared = new LinkedHashMap<String,Node>();
            var ambiguous = new HashSet<String>(); int children = 0;
            for (var node = properties.getFirstChild(); node != null; node = node.getNextSibling()) {
                if (++children > 1024) return false;
                if (!WORD.equals(node.getNamespaceURI())) continue;
                var name = node.getLocalName();
                if (!"headerReference".equals(name) && !"footerReference".equals(name)) continue;
                var type = node.getAttributes().getNamedItemNS(WORD, "type");
                var value = type == null ? "" : type.getNodeValue();
                if (!Set.of("default", "even", "first").contains(value)) { complete = false; continue; }
                var key = name + ":" + value;
                if (declared.putIfAbsent(key, node) != null) { ambiguous.add(key); complete = false; }
            }
            for (var entry : declared.entrySet()) {
                if (ambiguous.contains(entry.getKey())) continue;
                var reference = entry.getValue();
                var id = reference.getAttributes().getNamedItemNS(REL, "id");
                var relationship = id == null ? null : document.getPackagePart().getRelationship(id.getNodeValue());
                if (relationship == null || relationship.getTargetMode() == TargetMode.EXTERNAL) {
                    complete = false; continue;
                }
                var related = document.getRelationById(id.getNodeValue());
                boolean header = "headerReference".equals(reference.getLocalName());
                if (header ? !(related instanceof XWPFHeader) : !(related instanceof XWPFFooter)) {
                    complete = false; continue;
                }
                var story = (XWPFHeaderFooter)related;
                var name = story.getPackagePart().getPartName().getName();
                if (!read.add(name)) continue;
                var type = entry.getKey().substring(entry.getKey().indexOf(':') + 1);
                var label = "第 " + section + " 节，已声明" +
                    switch (type) { case "first" -> "首页"; case "even" -> "偶数页"; default -> "默认"; } +
                    (header ? "页眉" : "页脚");
                sink.read(story, label);
            }
        }
        return complete;
    }
}

