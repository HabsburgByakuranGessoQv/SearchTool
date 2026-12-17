import java.io.File;
import java.io.IOException;
import java.io.RandomAccessFile;
import java.util.Locale;
import org.apache.poi.hssf.usermodel.HSSFWorkbook;
import org.apache.poi.poifs.filesystem.POIFSFileSystem;
import org.apache.poi.ss.usermodel.Cell;
import org.apache.poi.ss.usermodel.CellType;
import org.apache.poi.ss.usermodel.DataFormatter;
import org.apache.poi.ss.usermodel.FormulaError;
import org.apache.poi.ss.usermodel.Row;
import org.apache.poi.ss.usermodel.Sheet;

/** Extracts only stored workbook content; the caller owns output limits and isolation. */
final class LegacyXlsExtractor {
    interface Sink {
        void emit(String kind,String text,String location) throws Exception;
        void alternatives(String raw,String displayed,String location) throws Exception;
        void numericDisplay(Cell cell,String displayed,boolean conditionalFormatting);
        void uncertainDisplay();
    }
    static boolean read(File input,Sink sink) throws Exception {
        boolean volume=input.getPath().regionMatches(true,0,"\\\\?\\Volume{",0,11);
        try(RandomAccessFile source=volume?new RandomAccessFile(input,"r"):null;
            POIFSFileSystem file=source==null?new POIFSFileSystem(input,true):new POIFSFileSystem(source.getChannel(),true,false)) {
            LegacyXlsProtection.verify(file);
            try(HSSFWorkbook book=new HSSFWorkbook(file.getRoot(),true)) {
                DataFormatter formatter=new DataFormatter(Locale.ROOT);
                formatter.setUseCachedValuesForFormulaCells(true);
                for(Sheet sheet:book) {
                boolean conditionalFormatting;
                try { conditionalFormatting=sheet.getSheetConditionalFormatting().getNumConditionalFormattings()>0; }
                catch(RuntimeException unsupported) { conditionalFormatting=true; }
                for(Row row:sheet)for(Cell cell:row) {
                    String location=sheet.getSheetName()+" ! "+cell.getAddress().formatAsString();
                    if(book.isSheetHidden(book.getSheetIndex(sheet))||book.isSheetVeryHidden(book.getSheetIndex(sheet)))location+="（隐藏工作表）";
                    if(cell.getCellType()==CellType.FORMULA) {
                        sink.uncertainDisplay();
                        sink.emit("formula",cell.getCellFormula(),location+"，公式");
                        switch(cell.getCachedFormulaResultType()) {
                            case NUMERIC -> emitNumeric(sink,finiteNumeric(cell),formatter.formatCellValue(cell),location,true);
                            case STRING -> sink.emit("cachedValue",cell.getStringCellValue(),location+"，已保存的值");
                            case BOOLEAN -> sink.emit("cachedValue",Boolean.toString(cell.getBooleanCellValue()),location+"，已保存的值");
                            case ERROR -> sink.emit("cachedValue",FormulaError.forInt(cell.getErrorCellValue()).getString(),location+"，已保存的值");
                            default -> { }
                        }
                    } else if(cell.getCellType()==CellType.NUMERIC) {
                        String raw=finiteNumeric(cell), display=formatter.formatCellValue(cell);
                        sink.numericDisplay(cell,display,conditionalFormatting);
                        emitNumeric(sink,raw,display,location,false);
                    } else sink.emit("cell",formatter.formatCellValue(cell),location);
                }}
                return SpreadsheetCommentExtractor.readLegacy(book, sink::emit);
            }
        }
    }
    private static String finiteNumeric(Cell cell) throws IOException {
        double value=cell.getNumericCellValue();
        if(!Double.isFinite(value))throw new IOException("Invalid numeric cell");
        return Double.toString(value);
    }
    private static void emitNumeric(Sink sink,String raw,String displayed,String location,boolean formula) throws Exception {
        if(displayed.isEmpty())sink.emit("cachedValue",raw,location+"，已保存的值");
        else if(displayed.equals(raw))sink.emit(formula?"cachedValue":"cell",displayed,location+(formula?"，已保存的值":""));
        else sink.alternatives(raw,displayed,location);
    }
    private LegacyXlsExtractor() {}
}
