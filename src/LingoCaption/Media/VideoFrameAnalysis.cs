using System.Numerics;

namespace LingoCaption.Media;

internal static class VideoFrameAnalysis
{
    private const int RegionColumns = 8;
    private const int RegionRows = 5;
    private const int HashColumns = 9;
    private const int HashRows = 8;
    private const double BlankPixelRatio = 0.85;
    private const double BlankContrastThreshold = 8;

    internal static ChangeMetrics ComputeChange(
        byte[] previousFrame,
        byte[] currentFrame,
        int width,
        int height)
    {
        ValidateFrame(previousFrame, width, height, nameof(previousFrame));
        ValidateFrame(currentFrame, width, height, nameof(currentFrame));

        long totalDifference = 0;
        double greatestRegionDifference = 0;
        double secondGreatestRegionDifference = 0;
        var regionWidth = width / RegionColumns;
        var regionHeight = height / RegionRows;

        for (var regionY = 0; regionY < RegionRows; regionY++)
        {
            for (var regionX = 0; regionX < RegionColumns; regionX++)
            {
                long regionDifference = 0;
                var startX = regionX * regionWidth;
                var startY = regionY * regionHeight;
                for (var y = startY; y < startY + regionHeight; y++)
                {
                    var rowOffset = y * width;
                    for (var x = startX; x < startX + regionWidth; x++)
                    {
                        var index = rowOffset + x;
                        regionDifference += Math.Abs(currentFrame[index] - previousFrame[index]);
                    }
                }

                totalDifference += regionDifference;
                var normalizedRegionDifference = regionDifference
                    / (regionWidth * regionHeight * 255d);
                if (normalizedRegionDifference > greatestRegionDifference)
                {
                    secondGreatestRegionDifference = greatestRegionDifference;
                    greatestRegionDifference = normalizedRegionDifference;
                }
                else if (normalizedRegionDifference > secondGreatestRegionDifference)
                {
                    secondGreatestRegionDifference = normalizedRegionDifference;
                }
            }
        }

        return new ChangeMetrics(
            totalDifference / (previousFrame.Length * 255d),
            (greatestRegionDifference + secondGreatestRegionDifference) / 2d);
    }

    internal static double ComputeRobustThreshold(
        IReadOnlyList<double> values,
        double floor,
        double factor)
    {
        ArgumentNullException.ThrowIfNull(values);
        ValidateFiniteNonNegative(floor, nameof(floor));
        ValidateFiniteNonNegative(factor, nameof(factor));

        if (values.Count == 0)
        {
            return floor;
        }

        var sortedValues = new double[values.Count];
        for (var index = 0; index < values.Count; index++)
        {
            var value = values[index];
            if (!double.IsFinite(value))
            {
                throw new ArgumentException("变化分数必须是有限数值。", nameof(values));
            }

            sortedValues[index] = value;
        }

        Array.Sort(sortedValues);
        var median = ComputeMedian(sortedValues);
        var deviations = new double[sortedValues.Length];
        for (var index = 0; index < sortedValues.Length; index++)
        {
            deviations[index] = Math.Abs(sortedValues[index] - median);
        }

        Array.Sort(deviations);
        var medianAbsoluteDeviation = ComputeMedian(deviations);
        return Math.Max(floor, median + factor * 1.4826d * medianAbsoluteDeviation);
    }

    internal static QualityMetrics AnalyzeQuality(byte[] frame, int width, int height)
    {
        ValidateFrame(frame, width, height, nameof(frame));

        long brightnessSum = 0;
        double squareSum = 0;
        var darkPixelCount = 0;
        var brightPixelCount = 0;
        foreach (var pixel in frame)
        {
            brightnessSum += pixel;
            squareSum += pixel * pixel;
            if (pixel < 16)
            {
                darkPixelCount++;
            }

            if (pixel > 240)
            {
                brightPixelCount++;
            }
        }

        var meanBrightness = brightnessSum / (double)frame.Length;
        var contrast = Math.Sqrt(Math.Max(
            0,
            squareSum / frame.Length - meanBrightness * meanBrightness));
        var darkPixelRatio = darkPixelCount / (double)frame.Length;
        var brightPixelRatio = brightPixelCount / (double)frame.Length;

        double laplacianSum = 0;
        double laplacianSquareSum = 0;
        var laplacianCount = 0;
        for (var y = 1; y < height - 1; y++)
        {
            var rowOffset = y * width;
            for (var x = 1; x < width - 1; x++)
            {
                var index = rowOffset + x;
                var laplacian = (4 * frame[index]
                                 - frame[index - 1]
                                 - frame[index + 1]
                                 - frame[index - width]
                                 - frame[index + width]) / 255d;
                laplacianSum += laplacian;
                laplacianSquareSum += laplacian * laplacian;
                laplacianCount++;
            }
        }

        var laplacianMean = laplacianSum / laplacianCount;
        var sharpness = Math.Max(
            0,
            laplacianSquareSum / laplacianCount - laplacianMean * laplacianMean);
        var isBlank = darkPixelRatio > BlankPixelRatio
                      || (brightPixelRatio > BlankPixelRatio
                          && contrast <= BlankContrastThreshold);

        return new QualityMetrics(
            sharpness,
            meanBrightness,
            contrast,
            darkPixelRatio,
            brightPixelRatio,
            isBlank);
    }

    internal static ulong ComputePerceptualHash(byte[] frame, int width, int height)
    {
        ValidateFrame(frame, width, height, nameof(frame));

        Span<double> samples = stackalloc double[HashColumns * HashRows];
        for (var sampleY = 0; sampleY < HashRows; sampleY++)
        {
            var startY = sampleY * height / HashRows;
            var endY = (sampleY + 1) * height / HashRows;
            for (var sampleX = 0; sampleX < HashColumns; sampleX++)
            {
                var startX = sampleX * width / HashColumns;
                var endX = (sampleX + 1) * width / HashColumns;
                long sum = 0;
                for (var y = startY; y < endY; y++)
                {
                    var rowOffset = y * width;
                    for (var x = startX; x < endX; x++)
                    {
                        sum += frame[rowOffset + x];
                    }
                }

                samples[sampleY * HashColumns + sampleX] = sum
                    / (double)((endX - startX) * (endY - startY));
            }
        }

        ulong hash = 0;
        var bitIndex = 0;
        for (var y = 0; y < HashRows; y++)
        {
            var rowOffset = y * HashColumns;
            for (var x = 0; x < HashColumns - 1; x++)
            {
                if (samples[rowOffset + x] > samples[rowOffset + x + 1])
                {
                    hash |= 1UL << bitIndex;
                }

                bitIndex++;
            }
        }

        return hash;
    }

    internal static int HammingDistance(ulong left, ulong right) =>
        BitOperations.PopCount(left ^ right);

    private static void ValidateFrame(byte[] frame, int width, int height, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(frame, parameterName);
        var hasSupportedDimensions = width == 160 && height == 90
                                     || width == 320 && height == 180;
        if (!hasSupportedDimensions)
        {
            var dimensionParameterName = width is 160 or 320
                ? nameof(height)
                : nameof(width);
            throw new ArgumentOutOfRangeException(
                dimensionParameterName,
                "灰度帧尺寸必须为 160×90 或 320×180。");
        }

        if (frame.Length != width * height)
        {
            throw new ArgumentException(
                $"灰度帧长度必须等于 {width * height} 字节。",
                parameterName);
        }
    }

    private static void ValidateFiniteNonNegative(double value, string parameterName)
    {
        if (!double.IsFinite(value) || value < 0)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                "数值必须是非负有限数。");
        }
    }

    private static double ComputeMedian(double[] sortedValues)
    {
        var middle = sortedValues.Length / 2;
        return sortedValues.Length % 2 == 0
            ? (sortedValues[middle - 1] + sortedValues[middle]) / 2d
            : sortedValues[middle];
    }

    internal readonly record struct ChangeMetrics(
        double GlobalDifference,
        double LocalDifference);

    internal readonly record struct QualityMetrics(
        double Sharpness,
        double MeanBrightness,
        double Contrast,
        double DarkPixelRatio,
        double BrightPixelRatio,
        bool IsBlank);
}
