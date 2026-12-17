import java.util.ArrayList;
import java.util.HashSet;
import java.util.Locale;
import java.util.Set;
import org.apache.poi.ss.usermodel.BuiltinFormats;
import org.apache.poi.ss.usermodel.DataFormatter;

/** Resolves only known built-in number formats; unknown formatting remains unreported. */
final class LegacyBiff5Formats {
    private record Style(int format,int parent,boolean isStyle,boolean useOwn) {}
    private static final Set<Integer> SUPPORTED=Set.of(0,1,2,3,4,9,10,14,15,16,17,18,19,20,21,22);
    private final ArrayList<Style> styles=new ArrayList<>();
    private final HashSet<Integer> overrides=new HashSet<>();
    private final DataFormatter formatter=new DataFormatter(Locale.ROOT);
    private boolean date1904,windowSeen,usable=true;
    private static int u16(byte[] b,int offset){return (b[offset]&255)|((b[offset+1]&255)<<8);}

    void style(byte[] data,int version) {
        int usedOffset=version==0x500?7:version==0x600?9:-1;
        int expected=version==0x500?16:version==0x600?20:-1;
        if(data.length!=expected||styles.size()>=4096){usable=false;return;}
        int options=u16(data,4),flags=data[usedOffset]&255;
        styles.add(new Style(u16(data,2),options>>>4,(options&4)!=0,(flags&4)!=0));
    }
    void customFormat(byte[] data) {
        if(data.length<2||overrides.size()>=4096){usable=false;return;}
        overrides.add(u16(data,0));
    }
    void dateWindow(byte[] data) {
        if(windowSeen||data.length!=2){usable=false;return;}
        windowSeen=true;int value=u16(data,0);
        if(value>1){usable=false;return;}date1904=value==1;
    }
    String displayed(double value,int xf) {
        if(!usable||xf<0||xf>=styles.size())return null;
        Style style=styles.get(xf);
        if(style.isStyle())return null;
        if(!style.useOwn()) {
            if(style.parent()<0||style.parent()>=styles.size())return null;
            style=styles.get(style.parent());
            if(!style.isStyle()||style.useOwn())return null;
        }
        int format=style.format();
        if(!SUPPORTED.contains(format)||overrides.contains(format))return null;
        String pattern=BuiltinFormats.getBuiltinFormat(format);
        if(pattern==null)return null;
        try {return formatter.formatRawCellContents(value,format,pattern,date1904);}
        catch(IllegalArgumentException error){return null;}
    }
}
