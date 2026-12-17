import java.util.*;
import org.apache.poi.openxml4j.opc.TargetMode;
import org.apache.poi.ss.util.CellAddress;
import org.apache.poi.xssf.model.CommentsTable;
import org.apache.poi.xssf.usermodel.*;
import org.openxmlformats.schemas.spreadsheetml.x2006.main.CTComment;

/** Classic stored comments only. Authors and threaded-comment metadata are not body text. */
final class SpreadsheetCommentExtractor {
    private static final String COMMENTS = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/comments";
    interface Sink { void emit(String kind, String text, String location) throws Exception; }


    /** HSSF drawing comments, not arbitrary shape text or authors. No cell is created. */
    static boolean readLegacy(org.apache.poi.hssf.usermodel.HSSFWorkbook book, Sink sink) throws Exception {
        boolean complete = true; int visited = 0;
        for (int sheetIndex = 0; sheetIndex < book.getNumberOfSheets(); sheetIndex++) {
            if (sheetIndex >= 10_000) return false;
            var sheet = book.getSheetAt(sheetIndex);
            var values = new TreeMap<CellAddress,org.apache.poi.hssf.usermodel.HSSFComment>(
                Comparator.comparingInt(CellAddress::getRow).thenComparingInt(CellAddress::getColumn));
            var ambiguous = new HashSet<CellAddress>();
            // Collect the whole bounded sheet before emitting: a duplicate must suppress both.
            try {
                var drawing = sheet.getDrawingPatriarch();
                if (sheet.getSheet().getNoteRecords().length != 0) complete = false;
                if (drawing == null) continue;
                var pending = new ArrayDeque<Iterator<org.apache.poi.hssf.usermodel.HSSFShape>>();
                pending.push(drawing.getChildren().iterator());
                var seen = Collections.newSetFromMap(new IdentityHashMap<org.apache.poi.hssf.usermodel.HSSFShape,Boolean>());
                int comments = 0;
                while (!pending.isEmpty()) {
                    var current = pending.peek();
                    if (!current.hasNext()) { pending.pop(); continue; }
                    if (++visited > 10_000) return false;
                    var shape = current.next();
                    if (!seen.add(shape)) { complete = false; continue; }
                    if (shape instanceof org.apache.poi.hssf.usermodel.HSSFComment comment) {
                        comments++;
                        int row = comment.getRow(), column = comment.getColumn();
                        if (row < 0 || row >= 65_536 || column < 0 || column >= 256) { complete = false; continue; }
                        var address = new CellAddress(row, column);
                        if (values.putIfAbsent(address, comment) != null) { ambiguous.add(address); complete = false; }
                    } else if (shape instanceof org.apache.poi.hssf.usermodel.HSSFShapeGroup group) {
                        if (pending.size() >= 32) { complete = false; continue; }
                        pending.push(group.getChildren().iterator());
                    }
                }
                var aggregate = sheet.getDrawingEscherAggregate();
                if (aggregate == null || aggregate.getTailRecords().size() != comments) complete = false;
            } catch (RuntimeException invalidDrawing) {
                // Optional drawing damage must not discard the already extracted cells.
                complete = false; continue;
            }
            var hidden = book.isSheetHidden(sheetIndex) || book.isSheetVeryHidden(sheetIndex);
            for (var entry : values.entrySet()) {
                if (ambiguous.contains(entry.getKey())) continue;
                String text;
                try {
                    var richText = entry.getValue().getString();
                    if (richText == null) { complete = false; continue; }
                    text = richText.getString();
                } catch (RuntimeException invalidText) { complete = false; continue; }
                var location = sheet.getSheetName() + " ! " + entry.getKey().formatAsString() +
                    (hidden ? "（隐藏工作表）" : "") + "，传统批注";
                // Sink failures and the caller's budget/cancellation are not swallowed.
                sink.emit("cellComment", text, location);
            }
        }
        return complete;
    }

    static boolean read(XSSFWorkbook book, Sink sink) throws Exception {
        boolean complete = true; int count = 0, sheetNumber = 0;
        for (var sheetIndex = 0; sheetIndex < book.getNumberOfSheets(); sheetIndex++) {
            if (++sheetNumber > 10_000) return false;
            var sheet = book.getSheetAt(sheetIndex);
            var references = sheet.getPackagePart().getRelationshipsByType(COMMENTS);
            if (references.size() == 0) continue;
            if (references.size() != 1) { complete = false; continue; }
            var reference = references.iterator().next();
            if (reference.getTargetMode() == TargetMode.EXTERNAL) { complete = false; continue; }
            var related = sheet.getRelationById(reference.getId());
            if (!(related instanceof CommentsTable table) || table.getCTComments().getCommentList() == null) {
                complete = false; continue;
            }
            var values = table.getCTComments().getCommentList();
            if (values.sizeOfCommentArray() > 10_000 - count) return false;
            count += values.sizeOfCommentArray();
            var comments = new TreeMap<CellAddress,CTComment>(
                Comparator.comparingInt(CellAddress::getRow).thenComparingInt(CellAddress::getColumn));
            var ambiguous = new HashSet<CellAddress>();
            for (var comment : values.getCommentList()) {
                var raw = comment.getRef();
                if (raw == null || !raw.matches("[A-Za-z]{1,3}[1-9][0-9]{0,6}")) { complete = false; continue; }
                var address = new CellAddress(raw);
                if (address.getRow() >= 1_048_576 || address.getColumn() >= 16_384) { complete = false; continue; }
                if (comments.putIfAbsent(address, comment) != null) { ambiguous.add(address); complete = false; }
            }
            var index = book.getSheetIndex(sheet);
            var hidden = book.isSheetHidden(index) || book.isSheetVeryHidden(index);
            for (var entry : comments.entrySet()) {
                if (ambiguous.contains(entry.getKey())) continue;
                var comment = entry.getValue();
                if (comment.getText() == null) { complete = false; continue; }
                var text = new XSSFRichTextString(comment.getText()).getString();
                var location = sheet.getSheetName() + " ! " + entry.getKey().formatAsString() +
                    (hidden ? "（隐藏工作表）" : "") + "，传统批注";
                sink.emit("cellComment", text, location);
            }
        }
        return complete;
    }
}

