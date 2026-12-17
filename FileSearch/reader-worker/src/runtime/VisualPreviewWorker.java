import java.awt.Graphics2D;
import java.awt.RenderingHints;
import java.awt.geom.AffineTransform;
import java.awt.image.BufferedImage;
import java.io.*;
import java.nio.file.*;
import java.util.*;
import javax.imageio.*;
import javax.imageio.stream.ImageInputStream;
import com.fasterxml.jackson.databind.ObjectMapper;
import com.drew.imaging.jpeg.JpegMetadataReader;
import com.drew.imaging.jpeg.JpegProcessingException;
import com.drew.metadata.exif.ExifIFD0Directory;
import org.apache.pdfbox.Loader;
import org.apache.pdfbox.pdmodel.*;
import org.apache.pdfbox.pdmodel.common.PDRectangle;
import org.apache.pdfbox.pdmodel.encryption.InvalidPasswordException;
import org.apache.pdfbox.rendering.*;

/** One staged file, one requested page, and no persistent image cache. */
public final class VisualPreviewWorker {
    private static final int MAX_EDGE = 1200, MAX_PIXELS = 1_000_000, MAX_PNG = 512 * 1024;
    private static final long MAX_SOURCE_PIXELS = 100_000_000L;
    private static final class PreviewFailure extends IOException {
        final String reason;
        PreviewFailure(String reason) { super(reason); this.reason = reason; }
    }
    private static final class PngLimit extends IOException {}
    private record PageImage(BufferedImage image, int pages, String provider) {}

    private static double boundedScale(double width, double height) throws PreviewFailure {
        if (!Double.isFinite(width) || !Double.isFinite(height) || width <= 0 || height <= 0)
            throw new PreviewFailure("InvalidDimensions");
        return Math.min(1, Math.min(MAX_EDGE / Math.max(width, height), Math.sqrt(MAX_PIXELS / (width * height))));
    }
    private static boolean isVolumeGuid(File input) {
        return input.getPath().regionMatches(true, 0, "\\\\?\\Volume{", 0, 11);
    }
    private static PageImage pdf(File input, int page) throws Exception {
        try (BoundedPdfInput source = isVolumeGuid(input) ? new BoundedPdfInput(input) : null;
             PDDocument document = source == null ? Loader.loadPDF(input) : Loader.loadPDF(source)) {
            // Match the existing reader policy, including empty-user-password encryption.
            if (document.isEncrypted()) throw new PreviewFailure("ProtectedSource");
            if (!document.getCurrentAccessPermission().canExtractContent()) throw new PreviewFailure("ProtectedSource");
            int count = document.getNumberOfPages();
            if (page < 1 || page > count) throw new PreviewFailure("PageOutOfRange");
            PDPage selected = document.getPage(page - 1);
            PDRectangle crop = selected.getCropBox();
            double scale = boundedScale(crop.getWidth(), crop.getHeight());
            int rotation = selected.getRotation();
            if (rotation % 90 != 0) throw new PreviewFailure("InvalidDimensions");
            PDFRenderer renderer = new PDFRenderer(document);
            renderer.setSubsamplingAllowed(true);
            BufferedImage image = renderer.renderImage(page - 1, (float)scale, ImageType.RGB);
            verifyOutputSize(image);
            return new PageImage(image, count, "visual:pdfbox-3.0.8-v1");
        }
    }
    private static PageImage raster(File input, int page, String format) throws Exception {
        if (!format.equals("TIFF") && page != 1) throw new PreviewFailure("PageOutOfRange");
        boolean jpeg = format.equals("JPEG");
        try (InputStream header = new FileInputStream(input)) {
            byte[] signature = header.readNBytes(8);
            boolean valid = switch (format) {
                case "JPEG" -> signature.length >= 2 && signature[0] == (byte)0xff && signature[1] == (byte)0xd8;
                case "BMP" -> signature.length >= 2 && signature[0] == 'B' && signature[1] == 'M';
                case "PNG" -> Arrays.equals(signature, new byte[]{(byte)137,80,78,71,13,10,26,10});
                case "GIF" -> signature.length >= 6 && signature[0] == 'G' && signature[1] == 'I' && signature[2] == 'F' &&
                    signature[3] == '8' && (signature[4] == '7' || signature[4] == '9') && signature[5] == 'a';
                case "TIFF" -> signature.length >= 4 && ((signature[0] == 'I' && signature[1] == 'I' && signature[2] == 42 && signature[3] == 0) ||
                    (signature[0] == 'M' && signature[1] == 'M' && signature[2] == 0 && signature[3] == 42));
                default -> false;
            };
            if (!valid)
                throw new PreviewFailure("InvalidImage");
        }
        Iterator<ImageReader> readers = ImageIO.getImageReadersByFormatName(format);
        if (!readers.hasNext()) throw new PreviewFailure("UnsupportedFormat");
        ImageReader reader = readers.next();
        try (ImageInputStream inputStream = ImageIO.createImageInputStream(input)) {
            if (inputStream == null) throw new PreviewFailure("InvalidImage");
            reader.setInput(inputStream, !format.equals("TIFF"), true);
            int count = format.equals("TIFF") ? reader.getNumImages(true) : 1;
            if (count < 1 || count > 1_000_000 || page > count) throw new PreviewFailure("PageOutOfRange");
            int imageIndex = page - 1;
            int width = reader.getWidth(imageIndex), height = reader.getHeight(imageIndex);
            double scale = boundedScale(width, height);
            if ((long)width * height > MAX_SOURCE_PIXELS) throw new PreviewFailure("ImageTooLarge");
            int sample = Math.max(1, (int)Math.ceil(1 / scale));
            ImageReadParam parameters = reader.getDefaultReadParam();
            parameters.setSourceSubsampling(sample, sample, 0, 0);
            BufferedImage image = reader.read(imageIndex, parameters);
            int orientation = 1;
            if (jpeg) {
                try (InputStream metadata = new FileInputStream(input)) {
                    ExifIFD0Directory exif = JpegMetadataReader.readMetadata(metadata).getFirstDirectoryOfType(ExifIFD0Directory.class);
                    if (exif != null) {
                        Integer value = exif.getInteger(ExifIFD0Directory.TAG_ORIENTATION);
                        if (value != null && value >= 1 && value <= 8) orientation = value;
                    }
                } catch (JpegProcessingException invalidMetadata) { /* The decoded pixels remain usable without orientation metadata. */ }
            }
            image = orient(image, orientation);
            verifyOutputSize(image);
            return new PageImage(image, count, format.equals("TIFF") ? "visual:tiff-imageio-v1" : "visual:imageio-v1");
        } finally { reader.dispose(); }
    }
    private static BufferedImage orient(BufferedImage image, int orientation) {
        if (orientation == 1) return image;
        int w = image.getWidth(), h = image.getHeight();
        AffineTransform transform = switch (orientation) {
            case 2 -> new AffineTransform(-1, 0, 0, 1, w, 0);
            case 3 -> new AffineTransform(-1, 0, 0, -1, w, h);
            case 4 -> new AffineTransform(1, 0, 0, -1, 0, h);
            case 5 -> new AffineTransform(0, 1, 1, 0, 0, 0);
            case 6 -> new AffineTransform(0, 1, -1, 0, h, 0);
            case 7 -> new AffineTransform(0, -1, -1, 0, h, w);
            case 8 -> new AffineTransform(0, -1, 1, 0, 0, w);
            default -> new AffineTransform();
        };
        BufferedImage result = new BufferedImage(orientation >= 5 ? h : w, orientation >= 5 ? w : h, BufferedImage.TYPE_INT_RGB);
        Graphics2D graphics = result.createGraphics();
        try { graphics.drawImage(image, transform, null); } finally { graphics.dispose(); image.flush(); }
        return result;
    }
    private static void verifyOutputSize(BufferedImage image) throws PreviewFailure {
        if (image == null || image.getWidth() > MAX_EDGE || image.getHeight() > MAX_EDGE ||
            (long)image.getWidth() * image.getHeight() > MAX_PIXELS) throw new PreviewFailure("InvalidDimensions");
    }
    private static byte[] encode(BufferedImage initial) throws Exception {
        BufferedImage image = initial;
        try {
            for (int attempt = 0; attempt < 4; attempt++) {
                ByteArrayOutputStream bytes = new ByteArrayOutputStream(64 * 1024);
                OutputStream bounded = new FilterOutputStream(bytes) {
                    @Override public void write(int value) throws IOException {
                        if (bytes.size() >= MAX_PNG) throw new PngLimit(); out.write(value);
                    }
                    @Override public void write(byte[] buffer, int offset, int length) throws IOException {
                        if (length > MAX_PNG - bytes.size()) throw new PngLimit(); out.write(buffer, offset, length);
                    }
                };
                try {
                    if (!ImageIO.write(image, "png", bounded)) throw new PreviewFailure("UnsupportedFormat");
                    return bytes.toByteArray();
                } catch (IOException limit) {
                    boolean boundedFailure = false;
                    for (Throwable cause = limit; cause != null; cause = cause.getCause())
                        if (cause instanceof PngLimit) boundedFailure = true;
                    if (!boundedFailure) throw limit;
                    if (attempt == 3) throw new PreviewFailure("ImageBudgetExceeded");
                    int width = Math.max(1, image.getWidth() * 2 / 3), height = Math.max(1, image.getHeight() * 2 / 3);
                    BufferedImage smaller = new BufferedImage(width, height, BufferedImage.TYPE_INT_ARGB);
                    Graphics2D graphics = smaller.createGraphics();
                    try {
                        graphics.setRenderingHint(RenderingHints.KEY_INTERPOLATION, RenderingHints.VALUE_INTERPOLATION_BILINEAR);
                        graphics.drawImage(image, 0, 0, width, height, null);
                    } finally { graphics.dispose(); image.flush(); }
                    image = smaller;
                }
            }
            throw new PreviewFailure("ImageBudgetExceeded");
        } finally { image.flush(); }
    }
    public static void main(String[] args) throws Exception {
        OfflineNetworkGuard.requireInstalled();
        if (args.length != 4 || !args[2].matches("[a-f0-9]{32}")) throw new IllegalArgumentException("Invalid request");
        int page = Integer.parseInt(args[3]);
        if (page < 1 || page > 1_000_000) throw new IllegalArgumentException("Invalid page");
        ImageIO.setUseCache(false);
        File input = new File(args[0]); Path output = Path.of(args[1]);
        Map<String,Object> result = new LinkedHashMap<>();
        result.put("protocol", 1); result.put("requestId", args[2]); result.put("page", page);
        result.put("protectedSource", false);
        try {
            String name = input.getName().toLowerCase(Locale.ROOT);
            PageImage rendered;
            if (name.endsWith(".pdf")) rendered = pdf(input, page);
            else if (name.endsWith(".png")) rendered = raster(input, page, "PNG");
            else if (name.endsWith(".jpg") || name.endsWith(".jpeg")) rendered = raster(input, page, "JPEG");
            else if (name.endsWith(".bmp")) rendered = raster(input, page, "BMP");
            else if (name.endsWith(".gif")) rendered = raster(input, page, "GIF");
            else if (name.endsWith(".tif") || name.endsWith(".tiff")) rendered = raster(input, page, "TIFF");
            else throw new PreviewFailure("UnsupportedFormat");
            byte[] png = encode(rendered.image());
            // PNG dimensions reflect any final byte-budget downsampling.
            result.put("png", png); result.put("width", java.nio.ByteBuffer.wrap(png, 16, 4).getInt());
            result.put("height", java.nio.ByteBuffer.wrap(png, 20, 4).getInt());
            result.put("pageCount", rendered.pages()); result.put("provider", rendered.provider());
            result.put("status", "complete");
        } catch (InvalidPasswordException password) {
            result.put("status", "failed"); result.put("reason", "ProtectedSource"); result.put("protectedSource", true);
        } catch (PreviewFailure failure) {
            result.put("status", "failed"); result.put("reason", failure.reason);
            if (failure.reason.equals("ProtectedSource")) result.put("protectedSource", true);
        } catch (Exception failure) { result.put("status", "failed"); result.put("reason", "InvalidImage"); }
        result.put("terminal", true);
        Path temporary = output.resolveSibling(output.getFileName() + ".writing");
        new ObjectMapper().writeValue(temporary.toFile(), result);
        Files.move(temporary, output, StandardCopyOption.ATOMIC_MOVE);
    }
}
