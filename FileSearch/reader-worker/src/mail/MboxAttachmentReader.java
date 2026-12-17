import java.io.*;
import java.util.*;
import org.apache.james.mime4j.codec.DecodeMonitor;
import org.apache.james.mime4j.codec.DecoderUtil;
import org.apache.james.mime4j.dom.field.ContentDispositionField;
import org.apache.james.mime4j.dom.field.ContentTypeField;
import org.apache.james.mime4j.field.DefaultFieldParser;
import org.apache.james.mime4j.parser.AbstractContentHandler;
import org.apache.james.mime4j.parser.MimeStreamParser;
import org.apache.james.mime4j.stream.*;

/** Mailbox-local MIME adapter. It does not change the existing EML/MSG worker or publish partial messages. */
final class MboxAttachmentReader {
    record Attachment(int part,String name,byte[] bytes) {}
    record Message(List<Attachment> attachments,boolean partial) {}
    static Message read(byte[] source,long maximum) throws Exception {
        var config=MimeConfig.custom().setStrictParsing(true).setMaxLineLen(65536).setMaxHeaderCount(256)
            .setMaxHeaderLen(262144).setMaxTotalHeaderCount(2048).setMaxTotalHeaderLen(1048576)
            .setMaxPartCount(256).setMaxNestingDepth(16).setMaxContentLen(16L*1024*1024).build();
        var handler=new Parts(maximum);var parser=new MimeStreamParser(config,DecodeMonitor.STRICT,null);
        parser.setContentDecoding(true);parser.setNoRecurse();parser.setContentHandler(handler);
        try(var input=new ByteArrayInputStream(source)) {parser.parse(input);}
        return new Message(List.copyOf(handler.attachments),handler.partial);
    }
    private static final class Part {
        final int index;boolean attachment,unavailable;String name;
        Part(int index) {this.index=index;}
    }
    private static final class Parts extends AbstractContentHandler {
        final List<Attachment> attachments=new ArrayList<>();final Deque<Part> parts=new ArrayDeque<>();
        final long maximum;int next,decoded;boolean started,partial;
        Parts(long maximum) {this.maximum=maximum;}
        @Override public void startMessage() {
            if(started)throw new IllegalArgumentException("Nested message");
            started=true;parts.push(new Part(next++));
        }
        @Override public void startBodyPart() {
            if(next>=256)throw new IllegalArgumentException("Too many parts");
            parts.push(new Part(next++));
        }
        @Override public void endBodyPart() {parts.pop();}
        @Override public void field(Field field) {
            if(!field.getName().equalsIgnoreCase("Content-Disposition") && !field.getName().equalsIgnoreCase("Content-Type"))return;
            var part=parts.peek();
            try {
                var parsed=DefaultFieldParser.parse(field.getRaw(),DecodeMonitor.STRICT);
                if(!parsed.isValidField())throw new IllegalArgumentException("Invalid MIME field");
                if(parsed instanceof ContentDispositionField disposition) {
                    part.attachment|=disposition.isAttachment();var name=disposition.getFilename();
                    if(name==null && field.getBody().toLowerCase(Locale.ROOT).matches("(?s).*;\\s*filename(?:\\*\\d+\\*?|\\*)?\\s*=.*"))
                        throw new IllegalArgumentException("Unconfirmed attachment name");
                    if(name!=null) {part.attachment=true;part.name=name;}
                } else if(parsed instanceof ContentTypeField type) {
                    var name=type.getParameter("name");
                    if(name==null && field.getBody().toLowerCase(Locale.ROOT).matches("(?s).*;\\s*name(?:\\*\\d+\\*?|\\*)?\\s*=.*"))
                        throw new IllegalArgumentException("Unconfirmed attachment name");
                    if(name!=null) {part.attachment=true;if(part.name==null)part.name=name;}
                }
            } catch(org.apache.james.mime4j.MimeException | IllegalArgumentException invalid) {part.unavailable=true;partial=true;}
        }
        @Override public void startMultipart(BodyDescriptor descriptor) {
            if(parts.peek().attachment || parts.peek().unavailable) {parts.peek().unavailable=true;partial=true;}
        }
        @Override public void body(BodyDescriptor descriptor,InputStream input) {
            var part=parts.peek();
            if(parts.stream().anyMatch(parent->parent.unavailable || parent!=part && parent.attachment)) {partial=true;return;}
            if(!part.attachment && !"message/rfc822".equalsIgnoreCase(descriptor.getMimeType()))return;
            try {
                var name=part.name==null || part.name.isEmpty()?"未命名附件-"+part.index:part.name;
                if(name.contains("=?"))name=DecoderUtil.decodeEncodedWords(name,DecodeMonitor.STRICT);
                if(name.isEmpty() || name.length()>32767 || name.indexOf('\0')>=0 || name.indexOf('\ufffd')>=0)throw new IOException("Invalid name");
                long remaining=Math.min(maximum,16L*1024*1024-decoded);
                if(remaining<0)throw new IOException("Decoded limit");
                var bytes=input.readNBytes((int)remaining+1);decoded+=bytes.length;
                if(bytes.length>remaining)throw new IOException("Decoded limit");
                attachments.add(new Attachment(part.index,name,bytes));
            } catch(IOException | IllegalArgumentException unsupported) {part.unavailable=true;partial=true;}
        }
    }
    private MboxAttachmentReader() {}
}
