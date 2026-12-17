import java.util.*;
import org.apache.pdfbox.cos.*;
import org.apache.pdfbox.pdmodel.PDDocument;

/** Read saved review text only; never render appearances or follow actions,
 * popup parents, reply chains, attachment references or external resources. */
final class PdfAnnotationText {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    private static final Set<String> TYPES=Set.of("Text","FreeText","Highlight","Underline","StrikeOut","Squiggly",
        "Stamp","Caret","Ink","Polygon","PolyLine","Square","Circle");
    static boolean read(PDDocument document,Sink sink) throws Exception {
        boolean complete=true;int entries=0;
        var seen=Collections.newSetFromMap(new IdentityHashMap<COSDictionary,Boolean>());
        for(int page=0;page<document.getNumberOfPages();page++) {
            if(page>=10000)return false;
            var owner=document.getPage(page).getCOSObject();
            var raw=owner.getDictionaryObject(COSName.ANNOTS);
            if(raw==null)continue;
            if(!(raw instanceof COSArray annotations)) {complete=false;continue;}
            if(annotations.size()>10000-entries)return false;
            for(int i=0;i<annotations.size();i++) {
                entries++;
                var value=annotations.getObject(i);
                if(!(value instanceof COSDictionary annotation) || !seen.add(annotation)) {complete=false;continue;}
                var type=annotation.getCOSName(COSName.SUBTYPE);
                if(type==null || !TYPES.contains(type.getName())) {complete=false;continue;}
                var declaredPage=annotation.getDictionaryObject(COSName.P);
                if(declaredPage!=null && declaredPage!=owner) {complete=false;continue;}
                String base="第 "+(page+1)+" 页，批注 "+(i+1);
                for(var field:new String[][] { {"Contents","正文"},{"T","作者"},{"Subj","主题"} }) {
                    var saved=annotation.getDictionaryObject(COSName.getPDFName(field[0]));
                    if(saved==null)continue;
                    if(!(saved instanceof COSString string)) {complete=false;continue;}
                    String text=string.getString();
                    if(!valid(text)) {complete=false;continue;}
                    if(!text.isEmpty())sink.emit("pdfAnnotation",text,base+" / "+field[1]);
                }
                if(annotation.containsKey(COSName.getPDFName("RC")))complete=false;
            }
        }
        return complete;
    }
    private static boolean valid(String text) {
        if(text==null || text.length()>65536)return false;
        for(int i=0;i<text.length();i++) {
            char c=text.charAt(i);
            if(c==0 || c=='\ufffd' || Character.isISOControl(c) && c!='\n' && c!='\r' && c!='\t')return false;
            if(Character.isHighSurrogate(c)) {if(++i>=text.length() || !Character.isLowSurrogate(text.charAt(i)))return false;}
            else if(Character.isLowSurrogate(c))return false;
        }
        return true;
    }
}
