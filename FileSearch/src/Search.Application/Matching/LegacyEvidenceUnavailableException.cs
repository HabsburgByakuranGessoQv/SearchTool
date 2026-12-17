namespace Search.Application;

// Keeps an incomplete legacy-evidence result distinct from file-access errors.
internal sealed class LegacyEvidenceUnavailableException() : IOException(LegacyBodyMatcher.UnavailableReason) { }
