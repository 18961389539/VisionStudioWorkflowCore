using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests.Nodes;

/// <summary>
/// Guards the zxing-cpp adapter contract that cannot be expressed by the type system:
/// the managed binding only exposes the symbol quad through Position.ToString(), so the
/// parser and the package's string format have to be pinned together. A package upgrade
/// that changes the shape must fail here instead of silently dropping overlay geometry.
/// </summary>
public sealed class BarcodeCppDecoderTests
{
    [Fact]
    public void ParsePosition_ReadsFourCornersFromBindingFormat()
    {
        var points = BarcodeCppDecoder.ParsePosition("144x144 255x144 255x255 144x255");

        Assert.Equal(4, points.Length);
        Assert.Equal((144d, 144d), points[0]);
        Assert.Equal((255d, 144d), points[1]);
        Assert.Equal((255d, 255d), points[2]);
        Assert.Equal((144d, 255d), points[3]);
    }

    [Fact]
    public void ParsePosition_ReadsFractionalCoordinates()
    {
        var points = BarcodeCppDecoder.ParsePosition("1265.7076x295.67734 1373.2922x295.42288");

        Assert.Equal(2, points.Length);
        Assert.Equal(1265.7076, points[0].X, 4);
        Assert.Equal(295.67734, points[0].Y, 5);
        Assert.Equal(1373.2922, points[1].X, 4);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("garbage")]
    [InlineData("144 255")]
    [InlineData("144x")]
    [InlineData("x144")]
    public void ParsePosition_ReturnsEmptyForMalformedInput(string position)
    {
        Assert.Empty(BarcodeCppDecoder.ParsePosition(position));
    }

    [Theory]
    [InlineData("QR_CODE", true)]
    [InlineData("DATA_MATRIX", true)]
    [InlineData("PDF_417", true)]
    [InlineData("AZTEC", true)]
    [InlineData("CODE_128", true)]
    [InlineData("EAN_13", true)]
    [InlineData("UPC_A", true)]
    [InlineData("CODABAR", true)]
    [InlineData("MICRO_QR", false)]
    [InlineData("DATABAR", false)]
    public void IsSupported_MatchesSymbologiesTheNodeCanRouteToNative(string projectFormat, bool expected)
    {
        Assert.Equal(expected, BarcodeCppDecoder.IsSupported(projectFormat));
    }
}
