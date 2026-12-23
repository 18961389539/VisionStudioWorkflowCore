using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class ImageWarpAffineNode : IVisionNodeExecutor
{
    public string Type => "image.warpAffine";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExecuteCoreAsync(context, node, cancellationToken);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private ValueTask<NodeExecutorResult> ExecuteCoreAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
using var ctx = PreprocessContract.Prepare(context, node, Type,
            new PreprocessOptions(AllowRoi: false, SpatialTransform: true, DefaultBackend: "jlvision"),
            cancellationToken: cancellationToken);
var source = ctx.Source;
var rawT = PixelAffine.Read(context);

var mappingDirection = node.GetString("mappingDirection", "forward").Trim().ToLowerInvariant();
if (mappingDirection is not ("forward" or "inverse"))
    throw new InvalidOperationException("image.warpAffine mappingDirection must be forward or inverse.");
var t = mappingDirection == "inverse" ? VisionTransform2DMath.Inverse(rawT) : rawT;

var determinant = t.H00 * t.H11 - t.H01 * t.H10;
var minDet = node.GetDouble("minDeterminant", 1e-6);
var maxCond = node.GetDouble("maxConditionNumber", 10_000);
if (!double.IsFinite(minDet) || minDet <= 0)
    throw new InvalidOperationException("image.warpAffine minDeterminant must be finite and > 0.");
if (!double.IsFinite(maxCond) || maxCond < 1)
    throw new InvalidOperationException("image.warpAffine maxConditionNumber must be finite and >= 1.");

var norm1A = Math.Max(Math.Abs(t.H00) + Math.Abs(t.H10), Math.Abs(t.H01) + Math.Abs(t.H11));
var norm1InvA = Math.Max(Math.Abs(t.H11) + Math.Abs(t.H10), Math.Abs(t.H01) + Math.Abs(t.H00)) / Math.Max(1e-18, Math.Abs(determinant));
var conditionNumber = norm1A * norm1InvA;
if (Math.Abs(determinant) < minDet || conditionNumber > maxCond)
    throw new InvalidOperationException(
        $"image.warpAffine.nearSingularMatrix: determinant={determinant:E3} (min={minDet:E3}), conditionNumber={conditionNumber:0.##} (max={maxCond:0.##}).");

var (width, height) = PixelAffine.Size(node, source.Width, source.Height);
var interpolation = node.GetString("interpolation", "linear").Trim().ToLowerInvariant();
if (interpolation is not ("nearest" or "linear" or "cubic" or "lanczos"))
    throw new InvalidOperationException("Interpolation must be nearest, linear, cubic or lanczos.");

var borderModeName = node.GetString("borderMode", "constant").Trim().ToLowerInvariant();
var borderType = borderModeName switch
{
    "constant" => BorderTypes.Constant,
    "reflect" => BorderTypes.Reflect,
    "reflect101" => BorderTypes.Reflect101,
    "replicate" => BorderTypes.Replicate,
    _ => throw new InvalidOperationException("image.warpAffine borderMode must be constant, reflect, reflect101 or replicate.")
};
var borderValue = node.GetDouble("borderValue", 0);
if (!double.IsFinite(borderValue) || borderValue is < 0 or > 65535)
    throw new InvalidOperationException("image.warpAffine borderValue must be finite in 0..65535.");

var tileSize = node.GetInt("tileSize", 0);
if (tileSize != 0 && (tileSize is < 64 or > 4096))
    throw new InvalidOperationException("image.warpAffine tileSize must be 0 (off) or within 64..4096.");

var useOpenCvPath = interpolation is "cubic" or "lanczos"
    || borderModeName != "constant"
    || borderValue != 0
    || tileSize > 0
    || source.Mat.Depth() != MatType.CV_8U
    || source.Mat.Channels() == 4;

Mat warpedMat;
var tileCount = 1;
string backendUsed;
if (!useOpenCvPath)
{
    backendUsed = "jlvision";
    using var native = JLVisionImages.FromMat(source.Mat);
    var matrix = PixelAffine.Native(t);
    using var matrixData = matrix.RawData;
    using var warped = native.AffineTransImageSize(matrix, interpolation == "nearest" ? "nearest_neighbor" : "bilinear", width, height);
    warpedMat = JLVisionImages.ToMat(warped);
}
else
{
    backendUsed = "opencv";
    var warp = AlignmentRegionNodeAlgorithms.WarpAffineOpenCv(
        source.Mat, t, width, height, interpolation, borderType, borderValue, tileSize, cancellationToken);
    warpedMat = warp.Image;
    tileCount = warp.TileCount;
}

// Exclude a one-pixel source margin for bilinear/higher-order interpolation.
var margin = interpolation == "nearest" ? 0 : 1;
using var support = new JlRegion();
if (source.Width > 2 * margin && source.Height > 2 * margin)
    support.GenRectangle1((double)margin, (double)margin, (double)source.Height - 1 - margin, (double)source.Width - 1 - margin);
else
    support.GenEmptyRegion();
var valid = PixelAffine.Transform(JLVisionRegions.FromNative(support, source.Width, source.Height, cancellationToken), t, width, height, cancellationToken);
var validPixelCount = valid.Components.Sum(component => component.Runs.Sum(run => (long)run.EndColumn - run.StartColumn + 1));
if (validPixelCount <= 0)
{
    warpedMat.Dispose();
    throw new InvalidOperationException("image.warpAffine validRegion is empty; the transform maps all source support outside the output canvas.");
}

var validMaskMat = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
var validMaskRows = validMaskMat.AsRows<byte>();
foreach (var comp in valid.Components)
    foreach (var run in comp.Runs)
    {
        if (run.Row < 0 || run.Row >= height) continue;
        var c0 = Math.Max(0, run.StartColumn);
        var c1 = Math.Min(width - 1, run.EndColumn);
        var span = validMaskRows[run.Row];
        for (var c = c0; c <= c1; c++) span[c] = 255;
    }
var validMaskImg = VisionImage.Own(validMaskMat);

// Affine decomposition: scaleX, scaleY, rotationDeg, shear
var scaleX = Math.Sqrt(t.H00 * t.H00 + t.H10 * t.H10);
var rotationDeg = Math.Atan2(t.H10, t.H00) * 180.0 / Math.PI;
var shear = scaleX > 1e-12 ? (t.H00 * t.H01 + t.H10 * t.H11) / (scaleX * scaleX) : 0d;
var scaleY = scaleX > 1e-12 ? determinant / scaleX : 0d;
var affineComponentsJson = JsonSerializer.Serialize(new
{
    mappingDirection,
    scaleX = Math.Round(scaleX, 6),
    scaleY = Math.Round(scaleY, 6),
    rotationDeg = Math.Round(rotationDeg, 6),
    shear = Math.Round(shear, 6),
    translationX = Math.Round(t.H02, 6),
    translationY = Math.Round(t.H12, 6),
    determinant = Math.Round(determinant, 8),
    conditionNumber = Math.Round(conditionNumber, 4)
});

VisionRoi? inputRoi = context.TryGetValue("roi", out var roiVal) ? roiVal.Require<VisionRoi>("roi") : node.GetRoi();
var warpedRoi = inputRoi is null ? null : TransformRoiAffine(inputRoi, t);

cancellationToken.ThrowIfCancellationRequested();
var diag = CoordinateValidation.Diagnostics(Type,
    ("width", width), ("height", height), ("interpolation", interpolation),
    ("mappingDirection", mappingDirection), ("borderMode", borderModeName), ("borderValue", borderValue),
    ("tileSize", tileSize), ("tileCount", tileCount),
    ("sourceWidth", source.Width), ("sourceHeight", source.Height), ("algorithmBackend", backendUsed),
    ("canvasAnchor", "output (0,0); translation terms are preserved when width/height change"),
    ("determinant", determinant), ("conditionNumber", conditionNumber),
    ("scaleX", scaleX), ("scaleY", scaleY), ("rotationDeg", rotationDeg), ("shear", shear),
    ("supportMarginPx", margin), ("validPixelCount", validPixelCount),
    ("roiWarped", warpedRoi is not null),
    ("validRegionContract", interpolation == "nearest" ? "nearest-neighbor source pixel support" : "interpolated source support eroded by 1 px"),
    ("coordinateContract", "source-to-target pixel-centre affine; origin top-left; homogeneous normalized; JLVision row/column corner conversion +0.5"),
    ("matrix", new[] { t.H00, t.H01, t.H02, t.H10, t.H11, t.H12, t.H20, t.H21, t.H22 }));

var outImg = VisionImage.Own(warpedMat);
var outputs = new Dictionary<string, VisionValue>
{
    ["image"] = VisionValue.Image(outImg),
    ["validRegion"] = VisionValue.Region(valid),
    ["validPixelCount"] = VisionValue.Integer(validPixelCount),
    ["affineComponentsJson"] = VisionValue.String(affineComponentsJson),
    ["diagnostics"] = VisionValue.String(diag)
};
if (warpedRoi is not null) outputs["warpedRoi"] = VisionValue.Roi(warpedRoi);

var summary = new Dictionary<string, object?>
{
    ["width"] = width, ["height"] = height, ["interpolation"] = interpolation,
    ["mappingDirection"] = mappingDirection, ["borderMode"] = borderModeName,
    ["tileSize"] = tileSize, ["tileCount"] = tileCount,
    ["scaleX"] = scaleX, ["scaleY"] = scaleY, ["rotationDeg"] = rotationDeg, ["shear"] = shear,
    ["determinant"] = determinant, ["conditionNumber"] = conditionNumber,
    ["affineComponentsJson"] = affineComponentsJson,
    ["validPixelCount"] = validPixelCount, ["algorithmBackend"] = backendUsed, ["diagnostics"] = diag
};
return ValueTask.FromResult(PreprocessContract.Finish(ctx, new NodeExecutorResult(outputs, summary),
    outputImage: outImg, validMaskImage: validMaskImg, algorithmBackend: backendUsed));
    }

    private static VisionRoi TransformRoiAffine(VisionRoi roi, VisionTransform2D t)
    {
VisionRoiPoint MapPt(double x, double y)
{
    var q = t.Apply(new VisionPoint2D(x, y));
    return new VisionRoiPoint(q.X, q.Y);
}

return roi.Type switch
{
    VisionRoiType.Rectangle => new VisionRoi(
        VisionRoiType.Polygon,
        Points:
        [
            MapPt(roi.X ?? 0, roi.Y ?? 0),
            MapPt((roi.X ?? 0) + (roi.Width ?? 0), roi.Y ?? 0),
            MapPt((roi.X ?? 0) + (roi.Width ?? 0), (roi.Y ?? 0) + (roi.Height ?? 0)),
            MapPt(roi.X ?? 0, (roi.Y ?? 0) + (roi.Height ?? 0))
        ]),
    VisionRoiType.Circle => roi with
    {
        X = t.Apply(new VisionPoint2D(roi.X ?? 0, roi.Y ?? 0)).X,
        Y = t.Apply(new VisionPoint2D(roi.X ?? 0, roi.Y ?? 0)).Y
    },
    VisionRoiType.Polygon => roi with
    {
        Points = roi.Points?.Select(p => MapPt(p.X, p.Y)).ToArray()
    },
    VisionRoiType.Brush => roi with
    {
        Strokes = roi.Strokes?.Select(s => s with
        {
            Points = s.Points.Select(p => MapPt(p.X, p.Y)).ToArray()
        }).ToArray()
    },
    _ => roi
};
    }
}
