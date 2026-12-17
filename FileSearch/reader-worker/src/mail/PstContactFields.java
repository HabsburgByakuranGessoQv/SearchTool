import com.pff.*;

/** Contact properties are an optional PST surface, kept separate from ordinary mail bodies. */
final class PstContactFields {
    interface Sink { void emit(String text,String label) throws Exception; }
    private record Property(int id,String label) {}
    private static final Property[] FIXED={
        new Property(0x3001,"显示名"),new Property(0x3a06,"名"),new Property(0x3a11,"姓"),
        new Property(0x3a16,"公司"),new Property(0x3a17,"职务"),new Property(0x3a18,"部门"),
        new Property(0x3a19,"办公室"),new Property(0x3a08,"公司电话"),new Property(0x3a09,"住宅电话"),
        new Property(0x3a1c,"移动电话"),new Property(0x3a15,"邮寄地址"),
        new Property(0x3a29,"公司街道"),new Property(0x3a2a,"公司邮编"),
        new Property(0x3a5d,"住宅街道")
    };
    private static final Property[] EMAIL={
        new Property(0,"显示名"),new Property(2,"地址类型"),new Property(3,"地址"),new Property(4,"原显示名")
    };
    static boolean read(PSTContact contact,Sink sink) throws Exception {
        boolean confirmed=true;
        for(var property:FIXED)confirmed &= emit(PstPropertyReader.read(contact,property.id(),
            property.id()==0x1000?2*1024*1024:65536),property.label(),sink);
        for(int mailbox=1;mailbox<=3;mailbox++)
            for(var property:EMAIL)confirmed &= emit(PstPropertyReader.readContactNamed(contact,
                0x8080+(mailbox-1)*16+property.id(),65536),"邮箱"+mailbox+" / "+property.label(),sink);
        confirmed &= PstBodyFields.read(contact,(text,format)->sink.emit(text,format+"备注"));
        return confirmed;
    }
    private static boolean emit(PstPropertyReader.Text value,String label,Sink sink) throws Exception {
        if(value.confirmed() && !value.value().isBlank())sink.emit(value.value(),label);
        return value.confirmed();
    }
    private PstContactFields() {}
}
