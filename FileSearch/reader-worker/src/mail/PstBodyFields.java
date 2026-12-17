import com.pff.*;

/** Choose one stored body representation, so alternate bodies cannot double the match count. */
final class PstBodyFields {
    interface Sink { void emit(String text,String format) throws Exception; }
    interface HtmlSource { PstPropertyReader.Text read() throws Exception; }
    interface RtfSource { PstPropertyReader.Text read() throws Exception; }
    static boolean read(PSTMessage message,Sink sink) throws Exception {
        var plain=PstPropertyReader.read(message,0x1000,2*1024*1024);
        return select(plain,()->PstPropertyReader.readHtml(message,2*1024*1024),()->{
            var stored=PstPropertyReader.readCompressedRtf(message);
            return stored.confirmed()?PstRtfBody.read(stored.value()):new PstPropertyReader.Text("",false);
        },sink);
    }
    static boolean select(PstPropertyReader.Text plain,HtmlSource htmlSource,RtfSource rtfSource,Sink sink) throws Exception {
        if(plain.confirmed() && !plain.value().isBlank()) {
            sink.emit(plain.value(),"纯文本");return true;
        }
        var html=htmlSource.read();boolean htmlConfirmed=html.confirmed();
        if(htmlConfirmed && !html.value().isBlank()) {
            var text=MailExtractor.htmlText(html.value());
            if(text.indexOf('\0')>=0 || text.indexOf('\ufffd')>=0 || text.indexOf('\ufffe')>=0)htmlConfirmed=false;
            else if(!text.isBlank()) {sink.emit(text,"HTML");return plain.confirmed();}
        }
        var rtf=rtfSource.read();
        if(rtf.confirmed() && !rtf.value().isBlank())sink.emit(rtf.value(),"RTF");
        return plain.confirmed() && htmlConfirmed && rtf.confirmed();
    }
    private PstBodyFields() {}
}
