import java.io.*;
import java.util.*;
import org.apache.poi.openxml4j.opc.*;

/** Added template/slideshow suffixes must match their declared main part. Never run VBA. */
final class PresentationPackageKinds {
    static boolean supports(String name) {
        return List.of(".pptx",".pptm",".potx",".potm",".ppsx",".ppsm").stream().anyMatch(name::endsWith);
    }
    static void verifyAdded(OPCPackage pkg,String name) throws Exception {
        String type;
        if(name.endsWith(".potx"))type="application/vnd.openxmlformats-officedocument.presentationml.template.main+xml";
        else if(name.endsWith(".potm"))type="application/vnd.ms-powerpoint.template.macroEnabled.main+xml";
        else if(name.endsWith(".ppsx"))type="application/vnd.openxmlformats-officedocument.presentationml.slideshow.main+xml";
        else if(name.endsWith(".ppsm"))type="application/vnd.ms-powerpoint.slideshow.macroEnabled.main+xml";
        else return; // Preserve established PPTX/PPTM semantics and source identities.
        var relationships=pkg.getRelationshipsByType("http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument");
        if(relationships.size()!=1)throw new IOException("UnsupportedPresentationMainPart");
        var relation=relationships.iterator().next();
        if(relation.getTargetMode()!=TargetMode.INTERNAL)throw new IOException("UnsupportedPresentationMainPart");
        var part=pkg.getPart(relation);
        if(part==null || !type.equals(part.getContentType()))throw new IOException("UnsupportedPresentationMainPart");
    }
}
