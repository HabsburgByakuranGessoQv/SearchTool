import java.util.*;
import org.w3c.dom.Node;
import org.apache.poi.xwpf.usermodel.*;
import org.openxmlformats.schemas.wordprocessingml.x2006.main.CTP;

/** Appended saved textbox paragraphs, never rendered page coordinates or duplicate fallback text. */
final class DocxTextBoxExtractor {
    private static final String W="http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static final String V="urn:schemas-microsoft-com:vml";
    private static final String WPS="http://schemas.microsoft.com/office/word/2010/wordprocessingShape";
    private static final String MC="http://schemas.openxmlformats.org/markup-compatibility/2006";
    interface Sink {void read(XWPFParagraph paragraph,String location) throws Exception;}
    private final XWPFDocument document;private final Sink sink;
    private final Set<Node> seen=Collections.newSetFromMap(new IdentityHashMap<>());
    private int nodes,boxes,paragraphs;private boolean complete=true;
    private DocxTextBoxExtractor(XWPFDocument document,Sink sink){this.document=document;this.sink=sink;}
    static boolean read(XWPFDocument document,List<Node> roots,Sink sink) throws Exception {
        var reader=new DocxTextBoxExtractor(document,sink);
        for(var root:roots)reader.walk(root,0,false,0);
        return reader.complete;
    }
    private void walk(Node node,int depth,boolean box,int boxNumber) throws Exception {
        if(depth>128 || ++nodes>1_000_000)throw new java.io.IOException("TextboxTraversalLimit");
        if(!seen.add(node))return;
        String ns=node.getNamespaceURI(),name=node.getLocalName();
        if(W.equals(ns) && Set.of("del","moveFrom","object").contains(name))return;
        if(MC.equals(ns) && "AlternateContent".equals(name)) {
            complete=false;var selected=branch(node);
            if(selected!=null)walk(selected,depth+1,box,boxNumber);
            return;
        }
        if(W.equals(ns) && "txbxContent".equals(name)) {
            var parent=node.getParentNode();
            boolean declared=parent!=null && ((V.equals(parent.getNamespaceURI()) && "textbox".equals(parent.getLocalName())) ||
                (WPS.equals(parent.getNamespaceURI()) && "txbx".equals(parent.getLocalName())));
            if(box || !declared){complete=false;return;}
            if(++boxes>10000)throw new java.io.IOException("TextboxCountLimit");
            box=true;boxNumber=boxes;
        }
        if(box && W.equals(ns) && "p".equals(name)) {
            if(++paragraphs>100000)throw new java.io.IOException("TextboxParagraphLimit");
            // Parse only the already loaded, selected paragraph DOM. Existing paragraph logic
            // still splits objects, handles note budgets and excludes unsupported inline content.
            // Parsing an element as the complex CTP type leaves the <w:p> as a
            // nested wrapper. Copy its contents into a typed paragraph instead.
            var parsed=CTP.Factory.parse(node);
            var paragraph=CTP.Factory.newInstance();
            try(var source=parsed.newCursor();var target=paragraph.newCursor()) {
                if(!source.toFirstChild())throw new java.io.IOException("TextboxParagraphMissing");
                target.toEndToken();
                source.copyXmlContents(target);
            }
            sink.read(new XWPFParagraph(paragraph,document),"已保存文本框 "+boxNumber+"，段落 "+paragraphs);
            return;
        }
        for(var child=node.getFirstChild();child!=null;child=child.getNextSibling())walk(child,depth+1,box,boxNumber);
    }
    private static Node branch(Node alternate) {
        Node selected=null,fallback=null;boolean ended=false,hasChoice=false;int count=0;
        for(var node=alternate.getFirstChild();node!=null;node=node.getNextSibling()) {
            if(node.getNodeType()!=Node.ELEMENT_NODE)continue;
            if(++count>64 || !MC.equals(node.getNamespaceURI()))return null;
            if("Fallback".equals(node.getLocalName())) {
                if(fallback!=null){return null;}fallback=node;ended=true;
            } else if("Choice".equals(node.getLocalName()) && !ended) {
                hasChoice=true;
                var requires=node.getAttributes().getNamedItem("Requires");
                if(requires==null || requires.getNodeValue().trim().isEmpty())return null;
                String raw=requires.getNodeValue().trim();if(raw.length()>1024)return null;
                boolean supported=true;
                for(String prefix:raw.split("\\s+"))supported &= WPS.equals(namespace(node,prefix));
                if(selected==null && supported)selected=node;
            } else return null;
        }
        return !hasChoice?null:selected!=null?selected:fallback;
    }
    private static String namespace(Node node,String prefix) {
        if(!prefix.matches("[A-Za-z_][A-Za-z0-9_.-]*"))return null;
        for(int depth=0;node!=null && depth<128;depth++,node=node.getParentNode()) {
            var attributes=node.getAttributes();if(attributes==null)continue;
            var declared=attributes.getNamedItem("xmlns:"+prefix);
            if(declared!=null)return declared.getNodeValue();
        }
        return null;
    }
}
