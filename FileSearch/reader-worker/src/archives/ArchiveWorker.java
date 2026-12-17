import java.io.*;
import java.nio.file.*;
import java.nio.file.attribute.FileTime;
import java.time.Duration;
import java.time.ZoneId;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.CRC32;
import com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.commons.compress.archivers.zip.ZipArchiveEntry;
import org.apache.commons.compress.archivers.zip.X5455_ExtendedTimestamp;
import org.apache.commons.compress.archivers.zip.X000A_NTFS;
import org.apache.commons.compress.archivers.zip.ZipFile;

/** The caller keeps the staged ZIP immutable; output names never come from archive entries. */
public final class ArchiveWorker {
    private static final int MAX_ENTRIES = 100_000, MAX_NAME_CHARACTERS = 1_000_000;
    private static final long MAX_MEMBER_BYTES = 1024L * 1024 * 1024;

    public static void main(String[] args) throws Exception {
        OfflineNetworkGuard.requireInstalled();
        if ((args.length != 7 && args.length != 8) || !args[2].matches("[a-f0-9]{32}") || !args[4].matches("[A-Fa-f0-9]{64}") ||
            !(args[3].equals("list") || args[3].equals("extract") || args[3].equals("batch")) ||
            (args[3].equals("batch") != (args.length == 8))) throw new IllegalArgumentException("Invalid request");
        var input = new File(args[0]); var output = Path.of(args[1]); var requestId = args[2];
        if (!output.getFileName().toString().equals("result-" + requestId + ".json")) throw new IllegalArgumentException("Invalid output name");
        var result = new LinkedHashMap<String,Object>();
        result.put("protocol", 1); result.put("requestId", requestId); result.put("terminal", true);
        try {
            var digest = MessageDigest.getInstance("SHA-256");
            try (var stream = new BufferedInputStream(new FileInputStream(input))) {
                byte[] buffer = new byte[65536]; int count;
                while ((count = stream.read(buffer)) != -1) digest.update(buffer, 0, count);
            }
            var actualHash = HexFormat.of().withUpperCase().formatHex(digest.digest());
            if (!actualHash.equalsIgnoreCase(args[4])) throw new IOException("SourceChanged");
            result.put("sourceHash", actualHash);
            try (var file = new RandomAccessFile(input, "r")) {
                var channel = new ZipReadChannel(file.getChannel());
                try (var zip = new ZipFile(channel, "staged ZIP", "UTF-8", true, false)) {
                    if (args[3].equals("list")) list(zip, Integer.parseInt(args[5]), result);
                    else if (args[3].equals("batch")) batch(zip, channel, args[5], Long.parseLong(args[6]), Long.parseLong(args[7]), output, requestId, result);
                    else extract(zip, Integer.parseInt(args[5]), Long.parseLong(args[6]), output, requestId, result);
                    if (channel.failure() != null) throw channel.failure();
                }
            }
        } catch (Exception failure) {
            var sourceHash = result.get("sourceHash");
            result.clear();
            result.put("protocol", 1); result.put("requestId", requestId); result.put("terminal", true);
            if (sourceHash != null) result.put("sourceHash", sourceHash);
            result.put("status", "failed");
            result.put("reason", reason(failure));
        }
        var temporary = output.resolveSibling(output.getFileName() + ".writing");
        try (var stream = Files.newOutputStream(temporary, StandardOpenOption.CREATE_NEW)) { new ObjectMapper().writeValue(stream, result); }
        Files.move(temporary, output, StandardCopyOption.ATOMIC_MOVE);
    }

    private static String reason(Exception failure) {
        var reason = failure.getMessage();
        return Set.of("SourceChanged", "InvalidEntryLimit", "InvalidEntryName", "InvalidMemberLimit",
            "UnsupportedMember", "ContentLimitReached", "CorruptMember").contains(reason == null ? "" : reason) ? reason : "ArchiveReadFailed";
    }

    private static void batch(ZipFile zip, ZipReadChannel channel, String indices, long memberMaximum, long totalMaximum,
                              Path output, String requestId, Map<String,Object> result) throws IOException {
        if (memberMaximum < 1 || memberMaximum > MAX_MEMBER_BYTES || totalMaximum < 1 || totalMaximum > MAX_MEMBER_BYTES)
            throw new IOException("InvalidMemberLimit");
        var parts = indices.split(",", -1);
        if (parts.length < 1 || parts.length > 256) throw new IOException("InvalidEntryLimit");
        var requested = new TreeSet<Integer>();
        try {
            for (var part : parts) {
                int index = Integer.parseInt(part);
                if (index < 0 || index >= MAX_ENTRIES || !requested.add(index)) throw new IOException("InvalidEntryLimit");
            }
        } catch (NumberFormatException failure) { throw new IOException("InvalidEntryLimit"); }
        var values = new ArrayList<Map<String,Object>>();
        var iterator = zip.getEntries(); int index = 0; long total = 0;
        while (iterator.hasMoreElements() && !requested.isEmpty()) {
            var entry = iterator.nextElement(); int current = index++;
            if (!requested.remove(current)) continue;
            var value = new LinkedHashMap<String,Object>(); value.put("index", current);
            try {
                long available = totalMaximum - total;
                if (entry.getSize() > available || available == 0 && entry.getSize() != 0) throw new IOException("ContentLimitReached");
                extractEntry(zip, entry, current, Math.min(memberMaximum, Math.max(1, available)), output, requestId + "-" + current, value);
                total += entry.getSize();
            } catch (Exception failure) {
                if (channel.failure() != null) throw channel.failure();
                Files.deleteIfExists(output.resolveSibling("member-" + requestId + "-" + current + ".part"));
                Files.deleteIfExists(output.resolveSibling("member-" + requestId + "-" + current + ".bin"));
                value.clear(); value.put("index", current); value.put("status", "failed"); value.put("reason", reason(failure));
            }
            values.add(value);
        }
        for (int missing : requested) {
            var value = new LinkedHashMap<String,Object>(); value.put("index", missing);
            value.put("status", "failed"); value.put("reason", "UnsupportedMember"); values.add(value);
        }
        result.put("entries", values); result.put("status", "complete");
    }

    private static void list(ZipFile zip, int maximum, Map<String,Object> result) throws IOException {
        if (maximum < 1 || maximum > MAX_ENTRIES) throw new IOException("InvalidEntryLimit");
        var entries = new ArrayList<Map<String,Object>>();
        var iterator = zip.getEntries(); int index = 0, characters = 0;
        boolean partial = false;
        while (iterator.hasMoreElements()) {
            var entry = iterator.nextElement(); var name = entry.getName();
            if (name == null || name.isEmpty()) throw new IOException("InvalidEntryName");
            if (index >= maximum || name.length() > MAX_NAME_CHARACTERS - characters) { partial = true; break; }
            characters += name.length();
            var value = new LinkedHashMap<String,Object>();
            value.put("index", index++); value.put("name", name); value.put("size", entry.getSize());
            value.put("compressedSize", entry.getCompressedSize()); value.put("directory", entry.isDirectory());
            value.put("link", entry.isUnixSymlink()); value.put("encrypted", entry.getGeneralPurposeBit().usesEncryption());
            value.put("nameUncertain", name.indexOf('\ufffd') >= 0);
            var unixExtra = entry.getExtraField(X5455_ExtendedTimestamp.HEADER_ID);
            var unix = unixExtra instanceof X5455_ExtendedTimestamp timestamp ? timestamp : null;
            var ntfsExtra = entry.getExtraField(X000A_NTFS.HEADER_ID);
            var ntfs = ntfsExtra instanceof X000A_NTFS timestamp ? timestamp : null;
            var unixModified = unix == null ? null : unix.getModifyFileTime();
            var ntfsModified = ntfs == null ? null : ntfs.getModifyFileTime();
            value.put("modifiedUtcMillis", unixModified == null && ntfsModified == null
                ? localDosTime(entry) : mergeTime(unixModified, ntfsModified));
            value.put("createdUtcMillis", mergeTime(unix == null ? null : unix.getCreateFileTime(), ntfs == null ? null : ntfs.getCreateFileTime()));
            value.put("accessedUtcMillis", mergeTime(unix == null ? null : unix.getAccessFileTime(), ntfs == null ? null : ntfs.getAccessFileTime()));
            value.put("dosAttributes", dosAttributes(entry));
            entries.add(value);
        }
        result.put("entries", entries); result.put("status", partial ? "partial" : "complete");
        if (partial) result.put("reason", "EntryLimitReached");
    }

    // ZIP's DOS timestamp has no timezone; interpret it as local except near timezone transitions.
    private static Long localDosTime(ZipArchiveEntry entry) {
        try {
            var local = entry.getTimeLocal();
            if (local == null || local.getYear() < 1980 || local.getYear() > 2107) return null;
            var rules = ZoneId.systemDefault().getRules();
            var offsets = rules.getValidOffsets(local);
            if (offsets.size() != 1) return null;
            var instant = local.toInstant(offsets.get(0));
            var previous = rules.previousTransition(instant.plusSeconds(1));
            var next = rules.nextTransition(instant.minusSeconds(1));
            var margin = Duration.ofHours(48);
            if (previous != null && Duration.between(previous.getInstant(), instant).abs().compareTo(margin) <= 0 ||
                next != null && Duration.between(instant, next.getInstant()).abs().compareTo(margin) <= 0) return null;
            return instant.toEpochMilli();
        } catch (RuntimeException invalid) { return null; }
    }

    private static Integer dosAttributes(ZipArchiveEntry entry) {
        if ((entry.getVersionMadeBy() >>> 8) != 0) return null;
        int raw = (int) (entry.getExternalAttributes() & 0xff);
        if (raw == 0 || (raw & ~0xb7) != 0 || ((raw & 0x10) != 0) != entry.isDirectory()) return null;
        return raw & 0x27;
    }

    private static Long mergeTime(FileTime unix, FileTime ntfs) {
        if (unix != null && ntfs != null && Math.floorDiv(unix.toMillis(), 1000) != Math.floorDiv(ntfs.toMillis(), 1000)) return null;
        var chosen = ntfs != null ? ntfs : unix;
        if (chosen == null) return null;
        long millis = chosen.toMillis();
        return millis < -62135596800000L || millis > 253402300799999L ? null : millis;
    }

    private static void extract(ZipFile zip, int index, long maximum, Path output, String requestId, Map<String,Object> result) throws IOException {
        if (index < 0 || index >= MAX_ENTRIES || maximum < 1 || maximum > MAX_MEMBER_BYTES) throw new IOException("InvalidMemberLimit");
        var iterator = zip.getEntries(); ZipArchiveEntry selected = null;
        for (int current = 0; iterator.hasMoreElements(); current++) {
            var entry = iterator.nextElement();
            if (current == index) { selected = entry; break; }
        }
        extractEntry(zip, selected, index, maximum, output, requestId, result);
    }

    private static void extractEntry(ZipFile zip, ZipArchiveEntry selected, int index, long maximum,
                                     Path output, String requestId, Map<String,Object> result) throws IOException {
        if (selected == null || !zip.canReadEntryData(selected) || selected.isDirectory() || selected.isUnixSymlink() ||
            selected.getGeneralPurposeBit().usesEncryption()) throw new IOException("UnsupportedMember");
        long size = selected.getSize();
        if (size < 0 || size > maximum) throw new IOException("ContentLimitReached");
        var temporary = output.resolveSibling("member-" + requestId + ".part");
        var destination = output.resolveSibling("member-" + requestId + ".bin");
        long written = 0; var crc = new CRC32();
        try (var source = zip.getInputStream(selected); var target = Files.newOutputStream(temporary, StandardOpenOption.CREATE_NEW)) {
            byte[] buffer = new byte[65536]; int count;
            while ((count = source.read(buffer)) != -1) {
                if (count > maximum - written || count > size - written) throw new IOException("ContentLimitReached");
                target.write(buffer, 0, count); crc.update(buffer, 0, count); written += count;
            }
        }
        if (written != size || selected.getCrc() < 0 || selected.getCrc() != crc.getValue()) throw new IOException("CorruptMember");
        Files.move(temporary, destination, StandardCopyOption.ATOMIC_MOVE);
        result.put("status", "complete"); result.put("index", index); result.put("name", selected.getName());
        result.put("nameUncertain", selected.getName().indexOf('\ufffd') >= 0);
        result.put("size", written); result.put("file", destination.getFileName().toString());
    }
}
