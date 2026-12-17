import java.util.*;
import org.apache.poi.hslf.usermodel.HSLFSlideShow;
import org.apache.poi.hslf.record.Comment2000;
import org.apache.poi.hslf.record.Comment2000Atom;
import org.apache.poi.hslf.record.CString;
import org.apache.poi.hslf.record.Record;
import org.apache.poi.hslf.record.RecordTypes;

/** Only classic comments in a slide's declared program-data path, never author metadata. */
final class LegacyPptCommentExtractor {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }

    static boolean read(HSLFSlideShow show,Sink sink) throws Exception {
        boolean complete=true; int inspected=0, page=0;
        for(var slide:show.getSlides()) {
            if(++page>10000)return false;
            List<Record> parents=List.of(slide.getSheetContainer());
            for(var type:new RecordTypes[]{RecordTypes.ProgTags,RecordTypes.ProgBinaryTag,RecordTypes.BinaryTagData}) {
                var next=new ArrayList<Record>();
                for(var parent:parents) {
                    var children=parent.getChildRecords();
                    if(children==null) {complete=false;continue;}
                    for(var child:children) {
                        if(++inspected>50000)return false;
                        if(child.getRecordType()==Short.toUnsignedInt(type.typeID))next.add(child);
                    }
                }
                parents=next;
            }
            var values=new LinkedHashMap<Integer,String>();
            var ambiguous=new HashSet<Integer>();
            for(var parent:parents) {
                var children=parent.getChildRecords();
                if(children==null) {complete=false;continue;}
                for(var child:children) {
                    if(++inspected>50000)return false;
                    if(!(child instanceof Comment2000 comment))continue;
                    var fields=comment.getChildRecords();
                    if(fields==null) {complete=false;continue;}
                    Comment2000Atom atom=null; CString text=null; int atoms=0, texts=0;
                    var numbers=new ArrayList<Integer>();
                    for(var field:fields) {
                        if(++inspected>50000)return false;
                        if(field instanceof Comment2000Atom value) {atom=value;atoms++;numbers.add(value.getNumber());}
                        else if(field instanceof CString value && value.getOptions()>>>4==1) {text=value;texts++;}
                    }
                    if(atoms!=1 || texts!=1 || atom==null || text==null || text.getText()==null) {
                        ambiguous.addAll(numbers);complete=false;continue;
                    }
                    int number=atom.getNumber();
                    if(values.putIfAbsent(number,text.getText())!=null) {ambiguous.add(number);complete=false;}
                }
            }
            for(var entry:values.entrySet()) {
                if(ambiguous.contains(entry.getKey()))continue;
                sink.emit("slideComment",entry.getValue(),"第 "+page+" 张幻灯片"+
                    (slide.isHidden()?"（隐藏）":"")+"，传统批注 "+Integer.toUnsignedString(entry.getKey()));
            }
        }
        return complete;
    }
    private LegacyPptCommentExtractor() {}
}

