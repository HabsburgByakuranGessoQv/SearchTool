import java.util.*;
import org.apache.poi.hwpf.HWPFDocument;
import org.apache.poi.hwpf.usermodel.Range;

/** Selects declared header/footer stories; separator and orphan ranges are not body text. */
final class LegacyDocStoryExtractor {
    interface Sink { void read(Range range,String location) throws Exception; }
    record Story(int start,int end,String location) {}
    record Selection(List<Story> stories,boolean complete) {}
    private static final String[] LABELS={"偶数页页眉","奇数页页眉","偶数页页脚","奇数页页脚","首页页眉","首页页脚"};

    static boolean read(HWPFDocument doc,Sink sink) throws Exception {
        var header=doc.getHeaderStoryRange();
        var fib=doc.getFileInformationBlock();
        var selection=select(doc.getTableStream(),fib.getPlcfHddOffset(),fib.getPlcfHddSize(),
            doc.getRange().numSections(),header.getStartOffset(),header.getEndOffset());
        for(var story:selection.stories())
            sink.read(new Range(story.start(),story.end(),doc),story.location());
        return selection.complete();
    }
    // Pure range decoding is separately checkable without opening a document or clamping corrupt CPs.
    static Selection select(byte[] table,int offset,int size,int sections,int start,int end) {
        if(table==null || offset<0 || size<0 || offset>table.length || size>table.length-offset ||
            start<0 || end<start || sections<0 || sections>10000)return new Selection(List.of(),false);
        if(size==0)return new Selection(List.of(),start==end);
        if(sections==0 || size<28 || size%4!=0 || size>240028)return new Selection(List.of(),false);
        if(integer(table,offset)!=0)return new Selection(List.of(),false);
        int count=size/4-1, length=end-start, previous=0;
        for(int i=0;i<=count;i++) {
            int position=integer(table,offset+4*i);
            if(position<previous || position>length)return new Selection(List.of(),false);
            previous=position;
        }
        int expected=6+6*sections;
        var stories=new ArrayList<Story>();
        for(int i=6;i<Math.min(count,expected);i++) {
            int from=integer(table,offset+4*i), through=integer(table,offset+4*(i+1));
            if(from==through)continue;
            stories.add(new Story(start+from,start+through,"第 "+((i-6)/6+1)+" 节，已保存"+LABELS[(i-6)%6]));
        }
        return new Selection(List.copyOf(stories),count==expected);
    }
    private static int integer(byte[] bytes,int offset) {
        return (bytes[offset]&255) | (bytes[offset+1]&255)<<8 | (bytes[offset+2]&255)<<16 | bytes[offset+3]<<24;
    }
    private LegacyDocStoryExtractor() {}
}

