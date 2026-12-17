namespace Search.Contracts;

public static class SavedScanConditionsContract
{
    public const int Format = 11;
    public const int LinkedDriveRootFormat = 11;
    public const int LargeRootFormat = 10;
    public const int LargeFuzzyFormat = 9;
    public const int CompoundTarRequestFormat = 8;
    public const int Protocol147FuzzyFormat = 7;
    public const int ExpandedFuzzyFormat = Protocol147FuzzyFormat;
    public const int LinkedScanFormat = 6;
    public const int FileListSourceFormat = 5;
    public const int ConverterReaderFormat = 4;
    public const int FilterReaderFormat = 3;
    public const int DeepFormat = 2;
    // The file is transported as base64 inside a bounded local protocol frame.
    public const int MaximumBytes = 512 * 1024;
}
