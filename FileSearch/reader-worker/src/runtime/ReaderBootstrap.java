import java.lang.reflect.InvocationTargetException;
import java.net.URL;
import java.net.URLClassLoader;
import java.nio.file.Path;
import java.util.Arrays;

/** Loaded with the offline guard by the JVM, before any parser classes are read. */
public final class ReaderBootstrap {
    public static void main(String[] args) throws Throwable {
        OfflineNetworkGuard.requireInstalled();
        if (args.length < 2) throw new IllegalArgumentException("Missing reader launch arguments");
        String worker = switch (args[1]) {
            case "DocumentWorker", "VisualPreviewWorker", "ArchiveWorker", "TarArchiveWorker",
                 "GzipArchiveWorker", "SingleStreamArchiveWorker", "SevenZArchiveWorker",
                 "RarArchiveWorker", "MailAttachmentWorker", "MboxAttachmentWorker",
                 "PstAttachmentWorker" -> args[1];
            default -> throw new IllegalArgumentException("Unknown reader worker");
        };
        Path assets = Path.of(args[0]);
        // The launcher's regular file classpath can mis-encode supplementary characters.
        URL[] locations = {assets.resolve("classes").toUri().toURL(),
                           assets.resolve("tika-app-3.3.3.jar").toUri().toURL()};
        Thread thread = Thread.currentThread();
        ClassLoader previous = thread.getContextClassLoader();
        try (var loader = new URLClassLoader(locations, ClassLoader.getPlatformClassLoader())) {
            thread.setContextClassLoader(loader);
            try {
                var main = Class.forName(worker, true, loader).getMethod("main", String[].class);
                main.invoke(null, (Object)Arrays.copyOfRange(args, 2, args.length));
            } catch (InvocationTargetException error) {
                throw error.getCause();
            } finally {
                thread.setContextClassLoader(previous);
            }
        }
    }
}
