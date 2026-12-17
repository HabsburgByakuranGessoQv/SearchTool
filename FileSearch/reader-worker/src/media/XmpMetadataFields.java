import com.adobe.internal.xmp.*;
import com.adobe.internal.xmp.properties.XMPPropertyInfo;
import com.drew.metadata.xmp.XmpDirectory;

/** Saved XMP leaf values only. Namespace/path identify each field; URI values are
 * literal text, never fetched. Arrays and structures do not become joined text. */
final class XmpMetadataFields {
    static final class Budget { int nodes,fields,characters; }
    static boolean read(XmpDirectory directory,int ordinal,Budget budget,ImageMetadataExtractor.Sink sink) throws Exception {
        var metadata=directory.getXMPMeta();
        if(metadata==null || directory.hasErrors())return false;
        XMPIterator iterator;
        try { iterator=metadata.iterator(); }
        catch(XMPException invalid) { return false; }
        boolean complete=true;
        String schemaNamespace=null;
        while(iterator.hasNext()) {
            if(++budget.nodes>16384)throw new ImageMetadataExtractor.LimitReached();
            Object next=iterator.next();
            if(!(next instanceof XMPPropertyInfo property)) {complete=false;continue;}
            var options=property.getOptions();
            if(options==null) {complete=false;continue;}
            if(options.isSchemaNode()) {
                schemaNamespace=property.getNamespace();
                continue;
            }
            if(options.isArray() || options.isStruct())continue;
            // Qualifiers describe a field rather than additional searchable prose.
            // Their full semantic effect is not claimed by this limited route.
            if(options.isQualifier()) {complete=false;continue;}
            String namespace=property.getNamespace(),path=property.getPath(),value=property.getValue();
            // Adobe's iterator reports no namespace for array items; they belong
            // to the current schema. Nested named properties retain their own.
            if(namespace==null)namespace=schemaNamespace;
            if(!valid(namespace,256,false) || !valid(path,512,false) || !valid(value,65536,true)) {complete=false;continue;}
            if(value.isEmpty())continue;
            if(++budget.fields>8192 || value.length()>1000000-budget.characters)throw new ImageMetadataExtractor.LimitReached();
            budget.characters+=value.length();
            sink.emit("imageMetadata",value,"图像元数据 / XMP #"+ordinal+" / "+namespace+" / "+path);
        }
        return complete;
    }
    private static boolean valid(String text,int maximum,boolean content) {
        if(text==null || text.length()>maximum || !content && text.isEmpty())return false;
        for(int i=0;i<text.length();i++) {
            char c=text.charAt(i);
            if(c=='\ufffd' || c==0 || Character.isISOControl(c) && !(content && (c=='\n' || c=='\r' || c=='\t')))return false;
            if(Character.isHighSurrogate(c)) {if(++i>=text.length() || !Character.isLowSurrogate(text.charAt(i)))return false;}
            else if(Character.isLowSurrogate(c))return false;
        }
        return true;
    }
}
