import java.io.*;
import java.nio.charset.StandardCharsets;
import java.time.LocalDate;
import java.util.*;
import java.util.regex.Pattern;

/** Conservative mboxrd framing. Each MIME message is parsed alone and each field keeps its own match range. */
final class MboxExtractor {
    interface Sink { void emit(String kind,String text,String location) throws Exception; }
    interface MessageSink { boolean read(int index,byte[] message) throws Exception; }
    static final class LimitReached extends IOException {}
    private static final class InvalidMailbox extends IOException {}
    private record Block(String kind,String text,String location) {}
    private static final int MAX_MESSAGE=16*1024*1024,MAX_LINE=65536;
    private static final Pattern ENVELOPE=Pattern.compile(
        "From [\\x21-\\x7e]+ (?:Mon|Tue|Wed|Thu|Fri|Sat|Sun) (Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec) +([0-9]{1,2}) " +
        "([0-9]{2}):([0-9]{2}):([0-9]{2})(?: (?:[A-Za-z]{1,5}|[+-][0-9]{4}))? ([0-9]{4})(?: remote from [\\x21-\\x7e]+)?");
    private static final List<String> MONTHS=List.of("Jan","Feb","Mar","Apr","May","Jun","Jul","Aug","Sep","Oct","Nov","Dec");
    static boolean read(File source,Sink sink) throws Exception {
        boolean[] complete={true};
        boolean structure=readMessages(source,(index,message)-> {
            complete[0]=emit(message,index,sink) && complete[0];return true;
        });
        return structure && complete[0];
    }
    /** Bounded framing shared only by the mailbox readers; message ordinals never depend on successful decoding. */
    static boolean readMessages(File source,MessageSink sink) throws Exception {
        if(source.length()>128L*1024*1024)throw new LimitReached();
        int messages=0;boolean body=false,sawHeader=false;int headerBytes=0;long bytes=0;
        ByteArrayOutputStream message=null;
        try(var input=new BufferedInputStream(new FileInputStream(source),65536)) {
            byte[] line;
            try {
                while((line=line(input))!=null) {
                    bytes+=line.length;if(bytes>128L*1024*1024)throw new LimitReached();
                    int length=contentLength(line);
                    if(starts(line,0,length,"From ")) {
                        if(!envelope(line,length))throw new InvalidMailbox();
                        if(message!=null) {
                            if(!body || !sawHeader)throw new InvalidMailbox();
                            if(!sink.read(++messages,message.toByteArray()))return false;
                        }
                        if(messages>=10000)throw new LimitReached();
                        message=new ByteArrayOutputStream();body=false;sawHeader=false;headerBytes=0;
                        continue;
                    }
                    if(message==null)throw new InvalidMailbox();
                    int skip=0;
                    if(!body) {
                        headerBytes+=line.length;if(headerBytes>262144)throw new LimitReached();
                        if(length==0) {if(!sawHeader)throw new InvalidMailbox();body=true;}
                        else if(line[0]==' ' || line[0]=='\t') {if(!sawHeader)throw new InvalidMailbox();}
                        else {
                            int colon=0;
                            while(colon<length && line[colon]!=':') {
                                int value=line[colon]&255;
                                if(value<33 || value>126 || "()<>@,;:\\\"/[]?={}".indexOf(value)>=0)throw new InvalidMailbox();
                                colon++;
                            }
                            if(colon==0 || colon==length)throw new InvalidMailbox();
                            var name=new String(line,0,colon,StandardCharsets.US_ASCII);
                            if(name.equalsIgnoreCase("Content-Length"))throw new InvalidMailbox();
                            sawHeader=true;
                        }
                    } else {
                        int greater=0;while(greater<length && line[greater]=='>')greater++;
                        if(greater>0 && starts(line,greater,length,"From "))skip=1;
                    }
                    if(line.length-skip>MAX_MESSAGE-message.size())throw new LimitReached();
                    message.write(line,skip,line.length-skip);
                }
                if(message==null)return source.length()==0;
                if(!body || !sawHeader)throw new InvalidMailbox();
                if(!sink.read(++messages,message.toByteArray()))return false;
            } catch(InvalidMailbox invalid) {return false;}
        }
        return true;
    }
    private static boolean emit(byte[] message,int index,Sink sink) throws Exception {
        var blocks=new ArrayList<Block>();
        try(var input=new ByteArrayInputStream(message)) {
            try {
                MailExtractor.read(input,(kind,text,location)-> {
                    if(blocks.size()>=512)throw new LimitReached();
                    blocks.add(new Block(kind,text,location));
                });
            } catch(LimitReached limit) {throw limit;}
            catch(Exception unsupportedMessage) {
                if("MailBodyTooLarge".equals(unsupportedMessage.getMessage()))throw new LimitReached();
                return false;
            }
        }
        // Sink limits/cancellation must propagate, never be mistaken for malformed MIME.
        for(var block:blocks)sink.emit(block.kind(),block.text(),"第 "+index+" 封邮件 / "+block.location());
        return true;
    }
    private static byte[] line(InputStream input) throws IOException {
        var line=new ByteArrayOutputStream();int value;
        while((value=input.read())!=-1) {
            if(line.size()>=MAX_LINE+2)throw new LimitReached();
            line.write(value);if(value=='\n')break;
        }
        return line.size()==0?null:line.toByteArray();
    }
    private static int contentLength(byte[] value) {
        int length=value.length;
        if(length>0 && value[length-1]=='\n')length--;
        if(length>0 && value[length-1]=='\r')length--;
        return length;
    }
    private static boolean starts(byte[] value,int offset,int length,String text) {
        if(text.length()>length-offset)return false;
        for(int i=0;i<text.length();i++)if(value[offset+i]!=(byte)text.charAt(i))return false;return true;
    }
    private static boolean envelope(byte[] value,int length) {
        if(length>4096)return false;
        var match=ENVELOPE.matcher(new String(value,0,length,StandardCharsets.US_ASCII));
        if(!match.matches())return false;
        try {
            LocalDate.of(Integer.parseInt(match.group(6)),MONTHS.indexOf(match.group(1))+1,Integer.parseInt(match.group(2)));
            return Integer.parseInt(match.group(3))<24 && Integer.parseInt(match.group(4))<60 && Integer.parseInt(match.group(5))<60;
        } catch(RuntimeException invalid) {return false;}
    }
    private MboxExtractor() {}
}
