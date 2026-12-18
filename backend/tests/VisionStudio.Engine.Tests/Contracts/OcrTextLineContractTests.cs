using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine;
using VisionStudio.Plugin.PpOcr;

namespace VisionStudio.Engine.Tests;

public sealed class OcrTextLineContractTests
{
    [Fact]
    public void AxisAlignedLine_EmitsSharedTextConfidenceAndQuad()
    {
        var json = OcrTextLineContract.Serialize(
        [
            OcrTextLineContract.FromAxisAligned("HELLO", 0.925, 10, 20, 30, 8)
        ]);
        var line = JsonDocument.Parse(json).RootElement[0];
        Assert.Equal("HELLO", line.GetProperty("text").GetString());
        Assert.Equal(0.925, line.GetProperty("confidence").GetDouble());
        Assert.Equal(0.925, line.GetProperty("score").GetDouble());
        Assert.Equal(10, line.GetProperty("x").GetDouble());
        Assert.Equal(20, line.GetProperty("y").GetDouble());
        Assert.Equal(30, line.GetProperty("width").GetDouble());
        Assert.Equal(8, line.GetProperty("height").GetDouble());
        var quad = line.GetProperty("quad");
        Assert.Equal(4, quad.GetArrayLength());
        Assert.Equal(10, quad[0][0].GetDouble());
        Assert.Equal(20, quad[0][1].GetDouble());
        Assert.Equal(40, quad[1][0].GetDouble());
        Assert.Equal(20, quad[1][1].GetDouble());
        Assert.Equal(40, quad[2][0].GetDouble());
        Assert.Equal(28, quad[2][1].GetDouble());
        Assert.Equal(10, quad[3][0].GetDouble());
        Assert.Equal(28, quad[3][1].GetDouble());
    }

    [Fact]
    public void QuadLine_UsesAxisAlignedBoundsAndKeepsCornerOrder()
    {
        var json = OcrTextLineContract.Serialize(
        [
            OcrTextLineContract.FromQuad("AI", 1.2, [(2, 4), (12, 5), (11, 15), (1, 14)])
        ]);
        var line = JsonDocument.Parse(json).RootElement[0];
        Assert.Equal(1, line.GetProperty("confidence").GetDouble());
        Assert.Equal(1, line.GetProperty("score").GetDouble());
        Assert.Equal(1, line.GetProperty("x").GetDouble());
        Assert.Equal(4, line.GetProperty("y").GetDouble());
        Assert.Equal(11, line.GetProperty("width").GetDouble());
        Assert.Equal(11, line.GetProperty("height").GetDouble());
        Assert.Equal(2, line.GetProperty("quad")[0][0].GetDouble());
        Assert.Equal(15, line.GetProperty("quad")[2][1].GetDouble());
    }

    [Fact]
    public void TsvWordsOnTheSameLine_BecomeOneBox()
    {
        const string tsv = "level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext\n" +
                           "5\t1\t1\t1\t1\t1\t0\t0\t10\t10\t90\tWORD\n" +
                           "5\t1\t1\t1\t1\t2\t12\t1\t10\t10\t80\tTWO\n" +
                           "5\t1\t1\t1\t2\t1\t0\t20\t8\t10\t70\tNEXT\n" +
                           "4\t1\t1\t1\t1\t0\t0\t0\t22\t11\t-1\t\n";
        var lines = OcrTextParsing.GroupIntoLines(OcrTextParsing.ParseTsvSourceWords(tsv, scale: 1, offsetX: 0, offsetY: 0));
        Assert.Equal(2, lines.Length);
        Assert.Equal("WORD TWO", lines[0].Text);
        Assert.Equal(0.85, lines[0].Confidence, 3);
        Assert.Equal(0, lines[0].X);
        Assert.Equal(0, lines[0].Y);
        Assert.Equal(22, lines[0].Width);
        Assert.Equal(11, lines[0].Height);
        Assert.Equal("NEXT", lines[1].Text);
        Assert.Equal(20, lines[1].Y);
    }

    [Fact]
    public void OcrAndPpOcr_ShareLineConfidenceAndCoordinatePorts()
    {
        var ocr = BuiltInNodeCatalog.Require("recognition.ocr");
        var ppocr = PpOcrTool.ToolDescriptor;
        foreach (var name in new[]
                 {
                     OcrTextLineContract.TextPort,
                     OcrTextLineContract.FoundPort,
                     OcrTextLineContract.ConfidencePort,
                     OcrTextLineContract.CountPort,
                     OcrTextLineContract.LinesPort
                 })
        {
            var traditional = Assert.Single(ocr.Outputs, port => port.Name == name);
            var neural = Assert.Single(ppocr.Outputs, port => port.Name == name);
            Assert.Equal(traditional.DataType, neural.DataType);
        }
    }
}
