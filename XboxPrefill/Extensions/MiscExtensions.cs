namespace XboxPrefill.Extensions
{
    public static class MiscExtensions
    {
        public static byte[] Decompress(this byte[] bytes)
        {
            using (var memoryStream = new MemoryStream(bytes))
            using (var gZipStream = new DeflateStream(memoryStream, CompressionMode.Decompress, true))
            using (var memoryStreamOutput = new MemoryStream())
            {
                gZipStream.CopyTo(memoryStreamOutput);
                var outputBytes = memoryStreamOutput.ToArray();

                return outputBytes;
            }
        }

        public static string ToHexString(this byte[] input)
        {
            return HexMate.Convert.ToHexString(input, HexFormattingOptions.Lowercase);
        }

    }
}