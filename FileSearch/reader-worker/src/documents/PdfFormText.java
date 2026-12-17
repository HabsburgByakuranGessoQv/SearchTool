import java.util.*;
import org.apache.pdfbox.cos.*;
import org.apache.pdfbox.pdmodel.PDDocument;

/** Reads saved AcroForm values without constructing fields, refreshing appearances,
 * evaluating calculations, resolving XFA or following widget/action references. */
final class PdfFormText {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    private final Sink sink;
    private final Set<COSDictionary> seen=Collections.newSetFromMap(new IdentityHashMap<COSDictionary,Boolean>());
    private int entries;
    private boolean complete=true;
    private PdfFormText(Sink sink) {this.sink=sink;}
    static boolean read(PDDocument document,Sink sink) throws Exception {
        var raw=document.getDocumentCatalog().getCOSObject().getDictionaryObject(COSName.getPDFName("AcroForm"));
        if(raw==null)return true;
        if(!(raw instanceof COSDictionary form) || form.containsKey(COSName.getPDFName("XFA")))return false;
        var fields=form.getDictionaryObject(COSName.getPDFName("Fields"));
        if(!(fields instanceof COSArray array) || array.size()>10000)return false;
        var reader=new PdfFormText(sink);
        for(int i=0;i<array.size();i++)reader.field(array.getObject(i),null,null,0,0);
        return reader.complete;
    }
    private void field(COSBase value,COSDictionary parent,String inheritedType,int inheritedFlags,int depth) throws Exception {
        if(++entries>10000 || depth>=64) {complete=false;return;}
        int ordinal=entries;
        if(!(value instanceof COSDictionary field) || !seen.add(field)) {complete=false;return;}
        if(field.getDictionaryObject(COSName.PARENT)!=parent) {complete=false;return;}
        String type=inheritedType;int flags=inheritedFlags;
        var rawType=field.getDictionaryObject(COSName.getPDFName("FT"));
        if(rawType!=null) {if(!(rawType instanceof COSName name)) {complete=false;return;}type=name.getName();}
        var rawFlags=field.getDictionaryObject(COSName.getPDFName("Ff"));
        if(rawFlags!=null) {
            if(!(rawFlags instanceof COSInteger number) || number.longValue()<0 || number.longValue()>Integer.MAX_VALUE) {complete=false;return;}
            flags=((COSInteger)rawFlags).intValue();
        }
        var rawKids=field.getDictionaryObject(COSName.KIDS);
        boolean childFields=false,widgets=false;
        if(rawKids!=null) {
            if(!(rawKids instanceof COSArray kids) || kids.size()>10000-entries) {complete=false;return;}
            for(int i=0;i<kids.size();i++) {
                var child=kids.getObject(i);
                if(child instanceof COSDictionary widget && COSName.getPDFName("Widget").equals(widget.getCOSName(COSName.SUBTYPE)) &&
                    !widget.containsKey(COSName.T) && !widget.containsKey(COSName.getPDFName("FT"))) {
                    widgets=true;
                    if(++entries>10000 || !seen.add(widget) || widget.getDictionaryObject(COSName.PARENT)!=field)complete=false;
                    // A widget is presentation only. Never read its V/AP/A/AA entries.
                } else {childFields=true;field(child,field,type,flags,depth+1);}
            }
        }
        if(childFields) {
            if(widgets || field.containsKey(COSName.V))complete=false;
            return;
        }
        if(!("Tx".equals(type) || "Ch".equals(type)) || (flags & 8192)!=0) {complete=false;return;}
        // Inherited values/default values cannot be assigned to this leaf without
        // additional field-tree semantics. Do not duplicate a parent's value.
        var saved=field.getDictionaryObject(COSName.V);
        if(saved==null) {if(parent!=null || field.containsKey(COSName.getPDFName("DV")))complete=false;return;}
        if(field.containsKey(COSName.getPDFName("RV")))complete=false;
        if(saved instanceof COSString text)emit(text,ordinal,1);
        else if("Ch".equals(type) && saved instanceof COSArray choices && choices.size()<=256) {
            // Validate the whole selected-value array before publishing any member.
            for(int i=0;i<choices.size();i++)
                if(!(choices.getObject(i) instanceof COSString text) || !valid(text.getString())) {complete=false;return;}
            for(int i=0;i<choices.size();i++)emit((COSString)choices.getObject(i),ordinal,i+1);
        } else complete=false;
    }
    private void emit(COSString value,int field,int part) throws Exception {
        String text=value.getString();
        if(!valid(text)) {complete=false;return;}
        if(!text.isEmpty())sink.emit("pdfFormValue",text,"PDF表单 "+field+" / 保存值 "+part);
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
