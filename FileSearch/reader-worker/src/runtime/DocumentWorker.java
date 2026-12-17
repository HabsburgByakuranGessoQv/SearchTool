import java.io.*;
import java.nio.file.*;
import java.util.*;
import java.math.BigDecimal;
import java.math.RoundingMode;
import java.text.DecimalFormat;
import java.text.DecimalFormatSymbols;
import com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.poi.openxml4j.opc.*;
import org.apache.poi.openxml4j.util.ZipSecureFile;
import org.apache.poi.openxml4j.util.ZipEntrySource;
import org.apache.poi.xwpf.usermodel.*;
import org.apache.poi.xssf.usermodel.*;
import org.apache.poi.xslf.usermodel.*;
import org.apache.poi.ss.usermodel.*;
import org.apache.poi.EncryptedDocumentException;
import org.apache.poi.hssf.OldExcelFormatException;
import org.apache.poi.poifs.filesystem.POIFSFileSystem;
import org.apache.pdfbox.Loader;
import org.apache.pdfbox.pdmodel.*;
import org.apache.pdfbox.pdmodel.encryption.InvalidPasswordException;
import org.apache.pdfbox.text.PDFTextStripper;

/** Reads only the staged input. Operating-system isolation is enforced by the host. */
public final class DocumentWorker {
    private static final int MAX_TEXT = 1_000_000;
    private static final int MAX_BLOCKS = 10_000;
    private static final List<Map<String,Object>> blocks = new ArrayList<>();
    private static int characters, slideShapes;
    private static boolean truncatedEmittedUnit, incompleteAlternatives, uncertainSpreadsheetDisplay;
    private static boolean uncertainDocxInline, uncertainDocxComments, uncertainSlideNotes, uncertainSlideComments, uncertainSpreadsheetComments, uncertainOdpNotes, uncertainOdtSupplements, uncertainOdsComments, uncertainMbox, uncertainImageMetadata, uncertainAudioMetadata, uncertainMediaMetadata, uncertainFlacMetadata, uncertainOggMetadata, uncertainPst;
    private static final class LimitReached extends IOException {}
    private static boolean uncertainPdfAnnotations;
    private static boolean uncertainPdfForms;
    private static Map<String,Object> map(Object... values) {
        var result=new LinkedHashMap<String,Object>();
        for(int i=0;i<values.length;i+=2)result.put((String)values[i],values[i+1]);
        return result;
    }
    private static void emit(String kind,String text,String location) throws LimitReached {
        if(text.isEmpty())return;
        if(blocks.size()>=MAX_BLOCKS)throw new LimitReached();
        int end=Math.min(text.length(),MAX_TEXT-characters);
        if(end<text.length() && end>0 && Character.isHighSurrogate(text.charAt(end-1)) && Character.isLowSurrogate(text.charAt(end)))end--;
        if(end>0){String part=text.substring(0,end);characters+=part.length();blocks.add(map("kind",kind,"text",part,"location",location));
            if(end<text.length())truncatedEmittedUnit=true;}
        if(end<text.length())throw new LimitReached();
    }
    // Attests only that the emitted spreadsheet text units were not truncated by this
    // worker. It does not claim complete workbook coverage or original-line identity.
    private static boolean completeSpreadsheetExtractedUnits(boolean ods) {
        var kinds=Set.of("cell","formula","cachedValue","cellComment");
        return blocks.stream().allMatch(block -> block.get("kind") instanceof String kind &&
            (kinds.contains(kind) || ods && kind.equals("commentText")) &&
            block.get("text") instanceof String text && !text.isEmpty() &&
            block.get("location") instanceof String location && !location.isEmpty());
    }
    // POI may silently fall back to General for an unsupported Excel format.
    // Only a small independently checked, non-rounding subset can support the
    // stronger line proof; ordinary extraction is never changed by this check.
    private static boolean verifiedNumericDisplay(Cell cell,String displayed) {
        try {
            if(displayed==null || cell.getCellStyle()==null)return false;
            String pattern=cell.getCellStyle().getDataFormatString();
            if(pattern==null)return false;
            double number=cell.getNumericCellValue();
            if(!Double.isFinite(number))return false;
            BigDecimal value=BigDecimal.valueOf(number);
            if(pattern.equalsIgnoreCase("General")) {
                BigDecimal normalized=value.stripTrailingZeros();
                if(normalized.precision()>10 || normalized.scale()>6 ||
                    normalized.abs().compareTo(new BigDecimal("999999999"))>0)return false;
                return displayed.equals(normalized.signum()==0 ? "0" : normalized.toPlainString());
            }
            if(!Set.of("0","0.00","#,##0","#,##0.00","0%","0.00%").contains(pattern))return false;
            DecimalFormat expected=new DecimalFormat(pattern,DecimalFormatSymbols.getInstance(Locale.ROOT));
            expected.setRoundingMode(RoundingMode.UNNECESSARY);
            return displayed.equals(expected.format(value));
        } catch(RuntimeException unsupported) {return false;}
    }
    private static final class BoundedPageWriter extends Writer {
        private final int limit;
        private final StringBuilder text=new StringBuilder();
        BoundedPageWriter(int limit){this.limit=limit;}
        private int take(int length){return Math.min(length,limit+1-text.length());}
        private void check() throws LimitReached {if(text.length()>limit)throw new LimitReached();}
        @Override public void write(char[] value,int offset,int length) throws IOException {
            Objects.checkFromIndexSize(offset,length,value.length);
            text.append(value,offset,take(length));check();
        }
        @Override public void write(String value,int offset,int length) throws IOException {
            Objects.checkFromIndexSize(offset,length,value.length());
            text.append(value,offset,offset+take(length));check();
        }
        @Override public void write(int value) throws IOException {text.append((char)value);check();}
        @Override public void flush() {}
        @Override public void close() {}
        String content(){return text.toString();}
    }
    private static boolean isVolumeGuid(File input) {
        return input.getPath().regionMatches(true, 0, "\\\\?\\Volume{", 0, 11);
    }
    private static OPCPackage openOffice(File input) throws Exception {
        if (!isVolumeGuid(input)) return OPCPackage.open(input, PackageAccess.READ);
        ZipEntrySource source = GuardedZipSource.open(input.getPath());
        try { return OPCPackage.open(source); }
        catch (Exception | Error failure) {
            try { source.close(); } catch (IOException | RuntimeException closeFailure) { failure.addSuppressed(closeFailure); }
            throw failure;
        }
    }
    private static void docx(File input) throws Exception {
        try(OPCPackage pkg=openOffice(input);XWPFDocument doc=new XWPFDocument(pkg)) {
            var commentRoots = new ArrayList<org.w3c.dom.Node>();
            commentRoots.add(doc.getDocument().getBody().getDomNode());
            int paragraph=0,table=0;
            for(IBodyElement element:doc.getBodyElements()) {
                if(element instanceof XWPFParagraph p)docxParagraph(p,"body","第 "+(++paragraph)+" 段");
                else if(element instanceof XWPFTable t) docxTable(t,"表 "+(++table),0);
            }
            uncertainDocxInline |= !DocxStoryExtractor.read(doc, (story, label) -> {
                int part = 0, nested = 0;
                for (IBodyElement element : story.getBodyElements()) {
                    if (element instanceof XWPFParagraph p) {
                        commentRoots.add(p.getCTP().getDomNode());
                        docxParagraph(p, "storyText", label + "，第 " + (++part) + " 段");
                    } else if (element instanceof XWPFTable t) {
                        commentRoots.add(t.getCTTbl().getDomNode());
                        docxTable(t, label + "，表 " + (++nested), 0);
                    }
                }
            });
            uncertainDocxComments |= !DocxCommentExtractor.read(doc, commentRoots, (comment, label) -> {
                int part = 0, tableNumber = 0;
                for (IBodyElement element : comment.getBodyElements()) {
                    if (element instanceof XWPFParagraph p) docxParagraph(p, "commentText", label + "，第 " + (++part) + " 段");
                    else if (element instanceof XWPFTable t) docxTable(t, label + "，表 " + (++tableNumber), 0);
                }
            });
            // Append separate stories after established content so old body offsets do not shift.
            uncertainDocxInline |= !DocxTextBoxExtractor.read(doc, commentRoots,
                (paragraphText, label) -> docxParagraph(paragraphText, "storyText", label));
        }
    }
    private static void docxTable(XWPFTable table,String tableLocation,int depth) throws LimitReached {
        docxTable(table,tableLocation,depth,0);
    }
    private static void docxTable(XWPFTable table,String tableLocation,int depth,int noteDepth) throws LimitReached {
        if(depth>=64)throw new LimitReached();
        int row=0;
        for(XWPFTableRow r:table.getRows()) {
            int col=0;row++;
            for(XWPFTableCell c:r.getTableCells()) {
                String location=tableLocation+"，第 "+row+" 行，第 "+(++col)+" 列";
                int part=0,nested=0;
                for(IBodyElement element:c.getBodyElements()) {
                    if(element instanceof XWPFParagraph p)
                        docxParagraph(p,"table",location+(c.getParagraphs().size()>1?"，第 "+(++part)+" 段":""),noteDepth);
                    else if(element instanceof XWPFTable child)
                        docxTable(child,location+"，嵌套表 "+(++nested),depth+1,noteDepth);
                }
            }
        }
    }
    private static boolean inlineObject(XWPFRun run,boolean inspectAlternate) {
        var value=run.getCTR();
        return value.sizeOfDrawingArray()!=0 || value.sizeOfPictArray()!=0 || value.sizeOfObjectArray()!=0 || inspectAlternate && containsAlternate(value.getDomNode());
    }
    private static boolean alternate(org.w3c.dom.Node node) {
        return "http://schemas.openxmlformats.org/markup-compatibility/2006".equals(node.getNamespaceURI()) && "AlternateContent".equals(node.getLocalName());
    }
    private static boolean containsNoteReference(org.w3c.dom.Node root) {
        var pending=new ArrayDeque<org.w3c.dom.Node>();pending.push(root);int count=1;
        while(!pending.isEmpty()) {
            var node=pending.pop();var name=node.getLocalName();
            if("http://schemas.openxmlformats.org/wordprocessingml/2006/main".equals(node.getNamespaceURI()) &&
                ("footnoteReference".equals(name) || "endnoteReference".equals(name) || "footnoteRef".equals(name) || "endnoteRef".equals(name)))return true;
            for(var child=node.getFirstChild();child!=null;child=child.getNextSibling()) {
                if(++count>100_000)return true;
                pending.push(child);
            }
        }
        return false;
    }
    private static boolean containsAlternate(org.w3c.dom.Node node) {
        var pending=new ArrayDeque<org.w3c.dom.Node>();pending.push(node);int count=1;
        while(!pending.isEmpty()) {
            var current=pending.pop();if(alternate(current))return true;
            for(var child=current.getFirstChild();child!=null;child=child.getNextSibling()) {
                if(++count>100_000)return true;
                pending.push(child);
            }
        }
        return false;
    }
    private static boolean alternateOnlyInDirectRuns(XWPFParagraph paragraph) {
        boolean found=false;int count=0;
        for(var child=paragraph.getCTP().getDomNode().getFirstChild();child!=null;child=child.getNextSibling()) {
            if(++count>100_000)return false;
            if(child.getNodeType()!=org.w3c.dom.Node.ELEMENT_NODE)continue;
            if(!"http://schemas.openxmlformats.org/wordprocessingml/2006/main".equals(child.getNamespaceURI()))return false;
            if("r".equals(child.getLocalName()))found|=containsAlternate(child);
            else if(!"pPr".equals(child.getLocalName()) || containsAlternate(child))return false;
        }
        return found;
    }
    private static boolean controlContainsObject(XWPFParagraph paragraph) {
        if(paragraph.getIRuns().stream().noneMatch(value->value instanceof XWPFSDT))return false;
        record NodeState(org.w3c.dom.Node node,boolean insideControl) {}
        var pending=new ArrayDeque<NodeState>();pending.push(new NodeState(paragraph.getCTP().getDomNode(),false));
        int visited=0,enqueued=1;
        while(!pending.isEmpty()) {
            if(++visited>100_000)return true;
            var current=pending.pop();var node=current.node();
            boolean word="http://schemas.openxmlformats.org/wordprocessingml/2006/main".equals(node.getNamespaceURI());
            boolean inside=current.insideControl() || word && "sdt".equals(node.getLocalName());
            if(inside && (alternate(node) || word && ("drawing".equals(node.getLocalName()) || "pict".equals(node.getLocalName()) || "object".equals(node.getLocalName()))))return true;
            for(var child=node.getFirstChild();child!=null;child=child.getNextSibling()) {
                if(++enqueued>100_000)return true;
                pending.push(new NodeState(child,inside));
            }
        }
        return false;
    }
    private static List<org.w3c.dom.Node> paragraphControls(XWPFParagraph paragraph) {
        var controls=new ArrayList<org.w3c.dom.Node>();
        for(var node=paragraph.getCTP().getDomNode().getFirstChild();node!=null;node=node.getNextSibling())
            if("http://schemas.openxmlformats.org/wordprocessingml/2006/main".equals(node.getNamespaceURI()) && "sdt".equals(node.getLocalName()))controls.add(node);
        long expected=paragraph.getIRuns().stream().filter(value->value instanceof XWPFSDT).count();
        return controls.size()==expected ? controls : List.of();
    }
    private record ControlParts(List<String> text,List<org.w3c.dom.Node> references) {}
    private static ControlParts controlTextParts(org.w3c.dom.Node control) {
        record NodeState(org.w3c.dom.Node node,boolean content) {}
        var pending=new ArrayDeque<NodeState>();pending.push(new NodeState(control,false));
        var parts=new ArrayList<String>();var references=new ArrayList<org.w3c.dom.Node>();int visited=0,enqueued=1,characters=0;
        while(!pending.isEmpty()) {
            if(++visited>100_000)return new ControlParts(List.of(),List.of());
            var current=pending.pop();var node=current.node();
            boolean word="http://schemas.openxmlformats.org/wordprocessingml/2006/main".equals(node.getNamespaceURI());
            var name=node.getLocalName();
            if(alternate(node) || word && ("drawing".equals(name) || "pict".equals(name) || "object".equals(name) || "del".equals(name) || "sdtPr".equals(name) || "sdtEndPr".equals(name)))continue;
            boolean content=current.content() || word && "sdtContent".equals(name);
            if(content && word && ("footnoteReference".equals(name) || "endnoteReference".equals(name))) {
                var parent=node.getParentNode();
                if(parent!=null && "r".equals(parent.getLocalName()) &&
                    "http://schemas.openxmlformats.org/wordprocessingml/2006/main".equals(parent.getNamespaceURI())) {
                    if(references.size()>=MAX_BLOCKS)return new ControlParts(List.of(),List.of());
                    references.add(node);
                }
                continue;
            }
            if(content && word && "t".equals(name)) {
                var buffer=new StringBuilder();
                for(var child=node.getFirstChild();child!=null;child=child.getNextSibling()) {
                    if(child.getNodeType()!=org.w3c.dom.Node.TEXT_NODE && child.getNodeType()!=org.w3c.dom.Node.CDATA_SECTION_NODE)return new ControlParts(List.of(),List.of());
                    var value=child.getNodeValue();if(value==null || value.length()>1_000_000-characters-buffer.length())return new ControlParts(List.of(),List.of());
                    buffer.append(value);
                }
                var value=buffer.toString();
                if(value.length()>1_000_000-characters)return new ControlParts(List.of(),List.of());
                characters+=value.length();parts.add(value);continue;
            }
            for(var child=node.getLastChild();child!=null;child=child.getPreviousSibling()) {
                if(++enqueued>100_000)return new ControlParts(List.of(),List.of());
                pending.push(new NodeState(child,content));
            }
        }
        return new ControlParts(parts,references);
    }
    private static void docxAddNote(org.w3c.dom.Node ref,XWPFParagraph paragraph,List<XWPFAbstractFootnoteEndnote> notes) throws LimitReached {
        if(!"http://schemas.openxmlformats.org/wordprocessingml/2006/main".equals(ref.getNamespaceURI()))return;
        var foot="footnoteReference".equals(ref.getLocalName());
        if(!foot && !"endnoteReference".equals(ref.getLocalName()))return;
        try {
            var id=ref.getAttributes().getNamedItemNS("http://schemas.openxmlformats.org/wordprocessingml/2006/main","id");
            int value=new java.math.BigInteger(id.getNodeValue().trim()).intValueExact();
            var note=foot?paragraph.getDocument().getFootnoteByID(value):paragraph.getDocument().getEndnoteByID(value);
            if(note!=null)notes.add(note);
            if(notes.size()>MAX_BLOCKS)throw new LimitReached();
        } catch(ArithmeticException | NumberFormatException | NullPointerException ignored) { }
    }
    private static void docxNoteRun(XWPFRun run,String kind,String location,StringBuilder text) throws LimitReached {
        for(var node=run.getCTR().getDomNode().getFirstChild();node!=null;node=node.getNextSibling()) {
            if(node.getNodeType()!=org.w3c.dom.Node.ELEMENT_NODE)continue;
            var word="http://schemas.openxmlformats.org/wordprocessingml/2006/main".equals(node.getNamespaceURI());
            var name=node.getLocalName();
            if(word && "rPr".equals(name))continue;
            if(word && "t".equals(name)) {
                for(var child=node.getFirstChild();child!=null;child=child.getNextSibling()) {
                    if(child.getNodeType()!=org.w3c.dom.Node.TEXT_NODE && child.getNodeType()!=org.w3c.dom.Node.CDATA_SECTION_NODE) {
                        emit(kind,text.toString(),location);text.setLength(0);break;
                    }
                    text.append(child.getNodeValue());
                }
            } else if(word && "tab".equals(name))text.append('\t');
            else if(word && ("br".equals(name) || "cr".equals(name)))text.append('\n');
            else {emit(kind,text.toString(),location);text.setLength(0);}
        }
    }
    private static void docxParagraph(XWPFParagraph paragraph,String kind,String location) throws LimitReached {
        docxParagraph(paragraph,kind,location,0);
    }
    private static void docxParagraph(XWPFParagraph paragraph,String kind,String location,int noteDepth) throws LimitReached {
        boolean unsafeControls=controlContainsObject(paragraph);
        boolean hasAlternate=containsAlternate(paragraph.getCTP().getDomNode());
        boolean hasNotes=containsNoteReference(paragraph.getCTP().getDomNode());
        boolean splitAll=hasNotes || hasAlternate && !alternateOnlyInDirectRuns(paragraph);
        if(!unsafeControls && !hasAlternate && !hasNotes && paragraph.getIRuns().stream().noneMatch(value->value instanceof XWPFRun run && inlineObject(run,false))) {
            emit(kind,paragraph.getText(),location);return;
        }
        uncertainDocxInline=true;
        var controls=unsafeControls||splitAll?paragraphControls(paragraph):List.<org.w3c.dom.Node>of();int controlIndex=0;
        var text=new StringBuilder();
        var notes=new ArrayList<XWPFAbstractFootnoteEndnote>();
        for(var element:paragraph.getIRuns()) {
            if(element instanceof XWPFRun run) {
                if(run.getCTR().sizeOfDelTextArray()!=0)continue;
                if(hasNotes && containsNoteReference(run.getCTR().getDomNode())) {
                    docxNoteRun(run,kind,location,text);
                    if(noteDepth<8) {
                        for(var ref=run.getCTR().getDomNode().getFirstChild();ref!=null;ref=ref.getNextSibling())docxAddNote(ref,paragraph,notes);
                    }
                } else if(inlineObject(run,hasAlternate)) {
                    emit(kind,text.toString(),location);text.setLength(0);
                    for(var part:run.getCTR().getTList())emit(kind,part.getStringValue(),location);
                } else if(splitAll && (!hasNotes || hasAlternate)) {
                    emit(kind,text.toString(),location);text.setLength(0);
                    emit(kind,run.toString(),location);
                }
                else text.append(run);
            } else if(element instanceof XWPFSDT sdt) {
                if(unsafeControls||splitAll){
                    emit(kind,text.toString(),location);text.setLength(0);
                    if(controlIndex<controls.size()) {
                        var content=controlTextParts(controls.get(controlIndex));
                        for(var part:content.text())emit(kind,part,location);
                        if(hasNotes && noteDepth<8)for(var ref:content.references())docxAddNote(ref,paragraph,notes);
                    }
                    controlIndex++;
                }
                else text.append(sdt.getContent().getText());
            }
            else text.append(element);
        }
        if(!hasNotes)text.append(paragraph.getFootnoteText());
        emit(kind,text.toString(),location);
        for(var note:notes) {
            var noteLocation=location+(note instanceof XWPFEndnote?"，尾注":"，脚注");
            int part=0,table=0;
            for(var body:note.getBodyElements()) {
                if(body instanceof XWPFParagraph p)docxParagraph(p,kind,noteLocation+"，第 "+(++part)+" 段",noteDepth+1);
                else if(body instanceof XWPFTable t)docxTable(t,noteLocation+"，表 "+(++table),0,noteDepth+1);
            }
        }
    }
    private static void xlsx(File input) throws Exception {
        // shortcut: bounded POI object model; add SAX before increasing the 128 MiB input limit.
        try(OPCPackage pkg=openOffice(input)) {
            verifySpreadsheetTemplate(pkg,input.getName().toLowerCase(Locale.ROOT));
            try(XSSFWorkbook book=new XSSFWorkbook(pkg)) {
                DataFormatter formatter=new DataFormatter(Locale.ROOT);
                formatter.setUseCachedValuesForFormulaCells(true);
                for(Sheet sheet:book) {
                boolean conditionalFormatting;
                try { conditionalFormatting=sheet.getSheetConditionalFormatting().getNumConditionalFormattings()>0; }
                catch(RuntimeException unsupported) { conditionalFormatting=true; }
                for(Row row:sheet)for(Cell cell:row) {
                    String location=sheet.getSheetName()+" ! "+cell.getAddress().formatAsString();
                    if(book.isSheetHidden(book.getSheetIndex(sheet)) || book.isSheetVeryHidden(book.getSheetIndex(sheet)))location+="（隐藏工作表）";
                    if(cell.getCellType()==CellType.FORMULA) {
                        uncertainSpreadsheetDisplay=true;
                        emit("formula",cell.getCellFormula(),location+"，公式");
                        String raw=((XSSFCell)cell).getRawValue();
                        if(raw==null || raw.isEmpty())continue;
                        String cached=switch(cell.getCachedFormulaResultType()) {
                            case STRING -> cell.getStringCellValue();
                            case NUMERIC -> finiteNumeric(cell);
                            case BOOLEAN -> Boolean.toString(cell.getBooleanCellValue());
                            case ERROR -> raw;
                            default -> "";
                        };
                        if(cell.getCachedFormulaResultType()==CellType.NUMERIC) {
                            String displayed=formatter.formatCellValue(cell);
                            if(!displayed.isEmpty() && !displayed.equals(cached)) {
                                emitAlternatives(cached,displayed,location);
                            } else emit("cachedValue",cached,location+"，已保存的值");
                        } else emit("cachedValue",cached,location+"，已保存的值");
                    } else if(cell.getCellType()==CellType.NUMERIC) {
                        String stored=((XSSFCell)cell).getRawValue();
                        if(stored==null || stored.isEmpty())continue;
                        String raw=finiteNumeric(cell);
                        String display=formatter.formatCellValue(cell);
                        // One uncertain cell already downgrades this worker
                        // response; avoid repeating the independent formatter
                        // check for every later numeric cell in the workbook.
                        if(!uncertainSpreadsheetDisplay && (conditionalFormatting || !verifiedNumericDisplay(cell,display)))
                            uncertainSpreadsheetDisplay=true;
                        if(display.isEmpty()) emit("cachedValue",raw,location+"，已保存的值");
                        else if(display.equals(raw)) emit("cell",display,location);
                        else emitAlternatives(raw,display,location);
                    } else emit("cell",formatter.formatCellValue(cell),location);
                }}
                uncertainSpreadsheetComments |= !SpreadsheetCommentExtractor.read(book, DocumentWorker::emit);
            }
        }
    }
    private static final class UnsupportedSpreadsheetTemplate extends IOException {}
    private static void verifySpreadsheetTemplate(OPCPackage pkg,String name) throws Exception {
        String expected;
        if(name.endsWith(".xltx"))expected="application/vnd.openxmlformats-officedocument.spreadsheetml.template.main+xml";
        else if(name.endsWith(".xltm"))expected="application/vnd.ms-excel.template.macroEnabled.main+xml";
        else return;
        var relationships=pkg.getRelationshipsByType("http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument");
        if(relationships.size()!=1)throw new UnsupportedSpreadsheetTemplate();
        var relation=relationships.iterator().next();
        if(relation.getTargetMode()!=TargetMode.INTERNAL)throw new UnsupportedSpreadsheetTemplate();
        var part=pkg.getPart(relation);
        if(part==null || !expected.equals(part.getContentType()))throw new UnsupportedSpreadsheetTemplate();
    }
    private static String finiteNumeric(Cell cell) throws IOException {
        double value=cell.getNumericCellValue();
        if(!Double.isFinite(value))throw new IOException("Invalid numeric cell");
        return Double.toString(value);
    }
    private static void xls(File input,Map<String,Object> result) throws Exception {
        try { uncertainSpreadsheetComments |= !LegacyXlsExtractor.read(input,new LegacyXlsExtractor.Sink() {
            public void emit(String kind,String text,String location) throws Exception {
                DocumentWorker.emit(kind,text,location);
            }
            public void alternatives(String raw,String displayed,String location) throws Exception {
                emitAlternatives(raw,displayed,location);
            }
            public void numericDisplay(Cell cell,String displayed,boolean conditionalFormatting) {
                if(!uncertainSpreadsheetDisplay && (conditionalFormatting || !verifiedNumericDisplay(cell,displayed)))
                    uncertainSpreadsheetDisplay=true;
            }
            public void uncertainDisplay() { uncertainSpreadsheetDisplay=true; }
        }); }
        catch(OldExcelFormatException legacy) {
            if(!blocks.isEmpty())throw legacy;
            result.put("scope","legacyCellsAndSavedResults");
            LegacyBiff5Extractor.read(input,new LegacyBiff5Extractor.Sink() {
                public void emit(String text,String location) throws Exception { DocumentWorker.emit("cell",text,location); }
                public void alternatives(String raw,String displayed,String location) throws Exception { emitAlternatives(raw,displayed,location); }
            });
        }
    }
    private static void emitAlternatives(String raw,String displayed,String location) throws LimitReached {
        int index=blocks.size();
        // A limit between the two representations must not assert that all
        // emitted raw/display associations are complete.
        incompleteAlternatives=true;
        try { emit("cachedValue",raw,location+"，已保存的值"); }
        catch(LimitReached limit) {
            // If the limit rejected the next pair before writing either part,
            // previously emitted pairs are still intact. A partially emitted
            // raw value must remain unconfirmed.
            if(blocks.size()==index) incompleteAlternatives=false;
            throw limit;
        }
        try { emit("cachedValue",displayed,location+"，显示值"); }
        catch(LimitReached limit) {
            if(blocks.size()==index+2) markAlternatives(index,true);
            throw limit;
        }
        markAlternatives(index,false);
        incompleteAlternatives=false;
    }
    private static void markAlternatives(int index,boolean partial) {
        blocks.get(index).put("alternativeGroup",index);blocks.get(index).put("alternativeRole","raw");
        blocks.get(index+1).put("alternativeGroup",index);blocks.get(index+1).put("alternativeRole","display");
        if(partial) {
            blocks.get(index+1).put("alternativePartial",true);
            blocks.get(index+1).put("location",blocks.get(index+1).get("location")+"（部分）");
        }
    }
    private static void pdf(File input) throws Exception {
        try(BoundedPdfInput source=isVolumeGuid(input) ? new BoundedPdfInput(input) : null;
            PDDocument document=source == null ? Loader.loadPDF(input) : Loader.loadPDF(source)) {
            if(document.isEncrypted())throw new EncryptedDocumentException("PasswordRequired");
            if(!document.getCurrentAccessPermission().canExtractContent())throw new SecurityException("ExtractionForbidden");
            // The stripper walks the entire page tree, even for a one-page range.
            PDFTextStripper stripper = new PDFTextStripper() {
                @Override public void processPage(PDPage page) throws IOException {
                    int number = getCurrentPageNo();
                    if (number > getEndPage()) return;
                    String location = "第 " + number + " 页";
                    BoundedPageWriter writer = new BoundedPageWriter(MAX_TEXT - characters);
                    output = writer;
                    try { super.processPage(page); }
                    catch (LimitReached limit) {
                        emit("nativeText", writer.content(), location);
                        throw limit;
                    }
                    emit("nativeText", writer.content(), location);
                }
            };
            stripper.setEndPage(document.getNumberOfPages());
            stripper.writeText(document, Writer.nullWriter());
            // Append separate fields only after all established native page text.
            uncertainPdfAnnotations=!PdfAnnotationText.read(document,DocumentWorker::emit);
            uncertainPdfForms=!PdfFormText.read(document,DocumentWorker::emit);
        }
    }
    private static void pptx(File input) throws Exception {
        try(OPCPackage pkg=openOffice(input)) {
            PresentationPackageKinds.verifyAdded(pkg,input.getName().toLowerCase(Locale.ROOT));
            try(XMLSlideShow slides=new XMLSlideShow(pkg)) {
            int page=0;
            for(XSLFSlide slide:slides.getSlides()) {
                page++;
                for(XSLFShape shape:slide.getShapes())slideShape(shape,"第 "+page+" 张幻灯片",0);
            }
            // Append notes only after all original slide text, preserving existing body offsets.
            uncertainSlideNotes |= !PptxNotesExtractor.read(slides, (shape, location) -> slideShape(shape, location, 0, true));
            uncertainSlideComments |= !PptxCommentExtractor.read(slides, DocumentWorker::emit);
            }
        }
    }
    private static void slideShape(XSLFShape shape,String location,int depth) throws Exception {
        slideShape(shape, location, depth, false);
    }
    private static void slideShape(XSLFShape shape,String location,int depth,boolean notes) throws Exception {
        if(depth>32 || ++slideShapes>10000)throw new LimitReached();
        if(shape instanceof XSLFGroupShape group) {
            for(XSLFShape child:group.getShapes())slideShape(child,location,depth+1,notes);
        } else if(shape instanceof XSLFTable table) {
            int row=0;
            for(XSLFTableRow r:table.getRows()) {
                int col=0;row++;
                for(XSLFTableCell cell:r.getCells())
                    slideParagraphs(cell, "slideTable",location+"，表格第 "+row+" 行，第 "+(++col)+" 列");
            }
        } else if(shape instanceof XSLFTextShape text) {
            if (notes) {
                var placeholder = text.getTextType();
                if (placeholder != null && placeholder != org.apache.poi.sl.usermodel.Placeholder.BODY &&
                    placeholder != org.apache.poi.sl.usermodel.Placeholder.VERTICAL_TEXT_BODY) return;
            }
            slideParagraphs(text, notes ? "notesText" : "slideText", location);
        }
    }
    private static void slideParagraphs(XSLFTextShape shape,String kind,String location) throws Exception {
        int part=0;
        for(XSLFTextParagraph paragraph:shape.getTextParagraphs())
            emit(kind,paragraph.getText(),location+(shape.getTextParagraphs().size()>1?"，第 "+(++part)+" 段":""));
    }
    public static void main(String[] args) throws Exception {
        OfflineNetworkGuard.requireInstalled();
        if((args.length!=3 && args.length!=4) || !args[2].matches("[a-f0-9]{32}") ||
            args.length==4 && !args[3].equals("raw-parts"))throw new IllegalArgumentException("Invalid request");
        boolean rawParts=args.length==4;
        File input=new File(args[0]); Path output=Path.of(args[1]);
        ZipSecureFile.setMinInflateRatio(0.01);
        ZipSecureFile.setMaxEntrySize(32L*1024*1024);
        ZipSecureFile.setMaxTextSize(MAX_TEXT);
        var result=map("protocol",1,"requestId",args[2],"blocks",blocks,"protectedSource",false);
        String name=input.getName().toLowerCase(Locale.ROOT);
        LegacyDocExtractor.FieldState docFields=(name.endsWith(".doc") || name.endsWith(".dot"))?new LegacyDocExtractor.FieldState():null;
        LegacyPptExtractor.State pptState=(name.endsWith(".ppt") || name.endsWith(".pot") || name.endsWith(".pps"))?new LegacyPptExtractor.State():null;
        try {
            if((name.endsWith(".docx") || name.endsWith(".dotx") || name.endsWith(".dotm")) || name.endsWith(".docm") || name.endsWith(".xlsx") || name.endsWith(".xlsm") || name.endsWith(".xltx") || name.endsWith(".xltm") || PresentationPackageKinds.supports(name)) {
                byte[] header=new byte[8];
                try(InputStream stream=new FileInputStream(input)){stream.readNBytes(header,0,8);}
                if(Arrays.equals(header,new byte[]{(byte)0xd0,(byte)0xcf,0x11,(byte)0xe0,(byte)0xa1,(byte)0xb1,0x1a,(byte)0xe1})) {
                    try(RandomAccessFile source=isVolumeGuid(input) ? new RandomAccessFile(input,"r") : null;
                        POIFSFileSystem file=source == null ? new POIFSFileSystem(input,true) : new POIFSFileSystem(source.getChannel(),true,false)) {
                        if(file.getRoot().hasEntry("EncryptedPackage") && file.getRoot().hasEntry("EncryptionInfo"))throw new EncryptedDocumentException("PasswordRequired");
                    }
                }
            }
            if(rawParts) {
                if(!RawDocumentParts.supports(name))throw new UnsupportedOperationException("UnsupportedRawPartsFormat");
                result.put("scope","rawDocumentParts");RawDocumentParts.read(input,DocumentWorker::emit);
            }
            else if((name.endsWith(".doc") || name.endsWith(".dot"))){result.put("scope","legacyWordParagraphs+headers+footers+notes");LegacyDocExtractor.read(input,DocumentWorker::emit,docFields);}
            else if((name.endsWith(".ppt") || name.endsWith(".pot") || name.endsWith(".pps"))){result.put("scope","legacySlideTextAndTables+notes+comments");LegacyPptExtractor.read(input,DocumentWorker::emit,pptState);}
            else if((name.endsWith(".docx") || name.endsWith(".dotx") || name.endsWith(".dotm")) || name.endsWith(".docm")){result.put("scope","body+tables+headers+footers+comments+textboxes");docx(input);}
            else if(name.endsWith(".xlsx") || name.endsWith(".xlsm") || name.endsWith(".xltx") || name.endsWith(".xltm")){result.put("scope","cells+formulas+cachedValues+hiddenSheets+comments");xlsx(input);}
            else if((name.endsWith(".xls") || name.endsWith(".xlt"))){result.put("scope","cells+formulas+cachedValues+hiddenSheets+comments");xls(input,result);}
            else if(name.endsWith(".pdf")){result.put("scope","nativePdfPages+reviewText+formValues");pdf(input);}
            else if(name.endsWith(".rtf")){result.put("scope","rtfText");RtfExtractor.read(input,MAX_TEXT,DocumentWorker::emit);}
            else if(name.endsWith(".odt") || name.endsWith(".ott")){
                boolean template=name.endsWith(".ott");
                result.put("scope",template ? "ottParagraphs+notes+comments+tables" : "odtParagraphs+notes+comments+tables");
                if(template)OttPackageGuard.verify(input);
                OdtExtractor.read(input,MAX_TEXT,DocumentWorker::emit);
                uncertainOdtSupplements = !OdtSupplementExtractor.read(input,MAX_TEXT,DocumentWorker::emit);
            }
            else if(name.endsWith(".odp")){
                result.put("scope","odpSlideText+notes+lists");
                OdtExtractor.read(input,MAX_TEXT,DocumentWorker::emit,true);
                uncertainOdpNotes = !OdpNotesExtractor.read(input,MAX_TEXT,DocumentWorker::emit);
            }
            else if(name.endsWith(".ods")){result.put("scope","odsCells+comments");OdsExtractor.read(input,MAX_TEXT,new OdsExtractor.Sink() {
                public void emit(String kind,String text,String location) throws Exception { DocumentWorker.emit(kind,text,location); }
                public void alternatives(String raw,String displayed,String location) throws Exception { emitAlternatives(raw,displayed,location); }
                public void uncertainDisplay() { uncertainSpreadsheetDisplay=true; }
            }); uncertainOdsComments = !OdsCommentExtractor.read(input,MAX_TEXT,DocumentWorker::emit);}
            else if(name.endsWith(".epub")){result.put("scope","epubSpineText+declaredFallbacks");EpubExtractor.read(input,MAX_TEXT,DocumentWorker::emit);}
            else if(name.endsWith(".vsdx")){result.put("scope","visioStoredShapeText");VisioTextExtractor.read(input,DocumentWorker::emit);}
            else if(name.endsWith(".xlsb")){result.put("scope","xlsbStoredCellValues");XlsbTextExtractor.read(input,DocumentWorker::emit);}
            else if(name.endsWith(".xps")){result.put("scope","xpsStoredGlyphs");XpsTextExtractor.read(input,DocumentWorker::emit);}
            else if(name.endsWith(".pst")){result.put("scope","pstUnicodeMessages+contacts+html+rtf");uncertainPst=!PstTextExtractor.read(input,DocumentWorker::emit);}
            else if(OggTagExtractor.supports(name)){result.put("scope","oggMetadata");uncertainOggMetadata=!OggTagExtractor.read(input,DocumentWorker::emit);}
            else if(name.endsWith(".flac")){result.put("scope","flacMetadata");uncertainFlacMetadata=!FlacTagExtractor.read(input,DocumentWorker::emit);}
            else if(MediaTagExtractor.supports(name)){result.put("scope","mediaMetadata");uncertainMediaMetadata=!MediaTagExtractor.read(input,DocumentWorker::emit);}
            else if(AudioTagExtractor.supports(name)){result.put("scope","audioMetadata");uncertainAudioMetadata=!AudioTagExtractor.read(input,DocumentWorker::emit);}
            else if(ImageMetadataExtractor.supports(name)){result.put("scope","imageMetadata+xmpFields");uncertainImageMetadata=!ImageMetadataExtractor.read(input,DocumentWorker::emit);}
            else if(name.endsWith(".mbox")){result.put("scope","mboxrdMessages");uncertainMbox=!MboxExtractor.read(input,DocumentWorker::emit);}
            else if(name.endsWith(".eml")){result.put("scope","plainMail");MailExtractor.read(input,DocumentWorker::emit);}
            else if(name.endsWith(".msg")){result.put("scope","outlookMessage");MsgExtractor.read(input,DocumentWorker::emit);}
            else if(PresentationPackageKinds.supports(name)){result.put("scope","slideText+tables+notes+comments");pptx(input);}
            else throw new UnsupportedOperationException("UnsupportedFormat");
            result.put("status",rawParts ? "partial" : "complete");
            if(rawParts)result.put("reason","RawDocumentPartsOnly");
        } catch(RawDocumentParts.LimitReached limit){result.put("status","partial");result.put("reason","ContentLimitReached");
        } catch(LimitReached | VisioTextExtractor.LimitReached | XlsbRecords.LimitReached | OttPackageGuard.LimitReached | XpsTextExtractor.LimitReached | PstTextExtractor.LimitReached | BoundedPstInput.LimitReached | OggTagExtractor.LimitReached | FlacTagExtractor.LimitReached | VorbisComments.LimitReached | MediaTagExtractor.LimitReached | AudioTagExtractor.LimitReached | ImageMetadataExtractor.LimitReached | MboxExtractor.LimitReached | LegacyPptExtractor.LimitReached | RtfExtractor.LimitReached | OdtExtractor.LimitReached | OdtSupplementExtractor.LimitReached | OdpNotesExtractor.LimitReached | OdsExtractor.LimitReached | OdsCommentExtractor.LimitReached | EpubExtractor.LimitReached limit){result.put("status","partial");result.put("reason","ContentLimitReached");}
        catch(InvalidPasswordException password){result.put("status","failed");result.put("reason","PasswordRequired");result.put("protectedSource",true);}
        catch(EncryptedDocumentException password){result.put("status","failed");result.put("reason","PasswordRequired");result.put("protectedSource",true);}
        catch(UnsupportedLegacyWordException legacy){result.put("status","failed");result.put("reason","UnsupportedLegacyWord");}
        catch(OldExcelFormatException legacy){result.put("status","failed");result.put("reason","UnsupportedLegacySpreadsheet");}
        catch(UnsupportedSpreadsheetTemplate invalid){result.put("status","failed");result.put("reason","UnsupportedSpreadsheetTemplate");}
        catch(Exception failure){result.put("status","failed");result.put("reason",failure.getClass().getSimpleName());}
        if(!rawParts && (name.endsWith(".xlsx") || name.endsWith(".xlsm") || name.endsWith(".xltx") || name.endsWith(".xltm") ||
            name.endsWith(".xls") || name.endsWith(".xlt") ||
            name.endsWith(".ods")) &&
            ("complete".equals(result.get("status")) || "partial".equals(result.get("status")) &&
                "ContentLimitReached".equals(result.get("reason"))) && !truncatedEmittedUnit &&
            !"legacyCellsAndSavedResults".equals(result.get("scope")) &&
            !uncertainSpreadsheetComments && !uncertainOdsComments && completeSpreadsheetExtractedUnits(name.endsWith(".ods")))
        {
            // V1 confirms emitted-unit/group boundaries only. Unknown display
            // formatting must downgrade the new line proof, not remove the
            // pre-existing non-line evidence for an otherwise intact prefix.
            int evidenceVersion=uncertainSpreadsheetDisplay?1:2;
            result.put("completeExtractedUnits",evidenceVersion);
            if(!incompleteAlternatives)result.put("completeAlternativeGroups",evidenceVersion);
        }
        if(docFields!=null && docFields.uncertainLineBreak) result.put("uncertainLineBreak",true);
        if(docFields!=null && docFields.uncertainStories) result.put("uncertainLegacyWordStories",true);
        if(docFields!=null && docFields.uncertainNotes) result.put("uncertainLegacyWordNotes",true);
        if(pptState!=null && pptState.uncertainText) result.put("uncertainSlideText",true);
        if(uncertainPst)result.put("uncertainPst",true);
        if(uncertainOggMetadata)result.put("uncertainOggMetadata",true);
        if(uncertainFlacMetadata)result.put("uncertainFlacMetadata",true);
        if(uncertainMediaMetadata)result.put("uncertainMediaMetadata",true);
        if(uncertainAudioMetadata)result.put("uncertainAudioMetadata",true);
        if(uncertainImageMetadata)result.put("uncertainImageMetadata",true);
        if(uncertainPdfAnnotations)result.put("uncertainPdfAnnotations",true);
        if(uncertainPdfForms)result.put("uncertainPdfForms",true);
        if(uncertainMbox)result.put("uncertainMbox",true);
        if(uncertainOdsComments)result.put("uncertainOdsComments",true);
        if(uncertainOdtSupplements)result.put("uncertainOdtSupplements",true);
        if(uncertainOdpNotes)result.put("uncertainOdpNotes",true);
        if(uncertainDocxInline)result.put("uncertainDocxInline",true);
        if(uncertainDocxComments)result.put("uncertainDocxComments",true);
        if(uncertainSlideNotes || pptState!=null && pptState.uncertainNotes)result.put("uncertainSlideNotes",true);
        if(uncertainSlideComments || pptState!=null && pptState.uncertainComments)result.put("uncertainSlideComments",true);
        if(uncertainSpreadsheetComments)result.put("uncertainSpreadsheetComments",true);
        result.put("terminal",true);
        Path temporary=output.resolveSibling(output.getFileName()+".writing");
        new ObjectMapper().writeValue(temporary.toFile(),result);
        Files.move(temporary,output,StandardCopyOption.ATOMIC_MOVE);
    }
}
