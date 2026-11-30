using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>Catalog contract for the built-in C# script node (2026-10-27).</summary>
internal static class CSharpScriptCatalog
{
    /// <summary>
    /// 脚本模板。**必须归一化为 LF**：raw string 的换行符跟随源文件检出状态
    /// （<c>core.autocrlf</c> / <c>.gitattributes</c> 决定），不归一化会让
    /// <c>catalog.generated.json</c> 的 hash 在不同机器上不同，quality-gate 的
    /// 目录新鲜度检查随机失败（2026-10-29 实测：提交里是 CRLF，CI 检出是 LF）。
    /// </summary>
    internal static readonly string DefaultSource =
        """
        var a = Input.Number("a");
        Output.Number = a * 2;
        """.ReplaceLineEndings("\n");

    private static readonly PortDescriptor Exec = new("exec", VisionDataType.Control);
    private static readonly PortDescriptor Next = new("next", VisionDataType.Control);
    private static readonly PortDescriptor Image = new("image", VisionDataType.Image);

    internal static readonly IReadOnlyList<NodeCatalogItem> Items =
    [
        new("script.csharp", "C# Script", "Script",
            [
                Exec,
                new("image", VisionDataType.Image, Required: false),
                new("a", VisionDataType.Any, Required: false), new("b", VisionDataType.Any, Required: false),
                new("c", VisionDataType.Any, Required: false), new("d", VisionDataType.Any, Required: false),
                new("e", VisionDataType.Any, Required: false), new("f", VisionDataType.Any, Required: false),
                new("g", VisionDataType.Any, Required: false), new("h", VisionDataType.Any, Required: false)
            ],
            [
                new("result", VisionDataType.Any, Required: false),
                new("image", VisionDataType.Image, Required: false),
                new("number", VisionDataType.Double, Required: false),
                new("text", VisionDataType.String, Required: false),
                new("boolean", VisionDataType.Boolean, Required: false),
                new("json", VisionDataType.String, Required: false),
                new("diagnostics", VisionDataType.String),
                Next
            ],
            [
                new("source", "Script Source", "textarea", DefaultSource, Group: "Script",
                    Description: "C# script body. Use Input.Number/Integer/Boolean/Text/Numbers/Points, Image (Mat), Output.Result/Number/Text/Boolean/Json/Image, Log and Fail. Top-level return also becomes result when Output.Result is not set. Use a using block or explicit Dispose for working Mats; top-level 'using var' declarations are not accepted by the Roslyn script parser in this build."),
                new("timeoutMs", "Timeout (ms)", "number", 250, 10, 10_000, 10, Unit: "ms", Group: "Limits",
                    Description: "Wall-clock budget checked at injected loop/function ticks. InProcess cannot interrupt native or BCL calls that do not yield. WorkerProcess also has a separate IPC timeout that can terminate the worker."),
                new("maxTicks", "Maximum Ticks", "number", 1_000_000, 100, 100_000_000, 1_000, Group: "Limits",
                    Description: "Maximum loop/function ticks before the script is stopped. The rewriter inserts a tick at every loop body and function entry."),
                new("maxOutputBytes", "Maximum Output Bytes", "number", 65_536, 1, 1_048_576, 1, Unit: "bytes", Group: "Limits",
                    Description: "Maximum UTF-8 size of Output.Result/Text/Json; structured data must use valid JSON. Result numbers must be finite."),
                new("maxImagePixels", "Maximum Image Pixels", "number", 16_777_216, 1, 100_000_000, 1, Unit: "px", Group: "Limits",
                    Description: "Maximum input/output image pixel count. The budget is checked before the input Mat is cloned and again for the output."),
                new("maxInputItems", "Maximum List Items", "number", 100_000, 1, 10_000_000, 1, Group: "Limits",
                    Description: "Maximum item count for NumberList/PointList/StringList inputs; oversized lists are rejected instead of copied into the script."),
                new("maxSourceBytes", "Maximum Source Bytes", "number", 262_144, 1_024, 4_194_304, 1, Unit: "bytes", Group: "Limits",
                    Description: "Maximum UTF-8 source size compiled by Roslyn. Lower it for locked-down stations; the cache is LRU-bounded to 64 compiled scripts.")
            
                ,new("approvedSourceSha256", "Approved Source Sha256", "text", "", Group: "Advanced", Internal: true, Description: "Read by the executor; exposed for tuning and traceability."),
                new("scriptApproved", "Script Approved", "boolean", false, Group: "Advanced", Internal: true, Description: "Read by the executor; exposed for tuning and traceability."),],
            "Run trusted C# code with typed inputs and an optional OpenCV Mat image. Image input is cloned after the pixel budget is checked; image output is owned by the result. Working Mats created through CreateMat/Track are disposed on success, failure and timeout. Input lists, source bytes, output strings/JSON and image pixels are bounded; Result numbers must be finite. The runtime references only a minimal BCL surface plus OpenCvSharp and VisionStudio.Scripting; file/network/reflection/process/threading APIs and #r/#load directives are rejected by a syntax-tree denylist (unlisted APIs are allowed). Loops and function entries receive a cooperative tick budget. Set Output.Result/Number/Text/Boolean/Json/Image or return a primitive value; at least one output is required. The host can run scripts in-process or in a worker process; the supplied production configuration defaults to WorkerProcess, but deployments may override it. Neither mode is a hard OS sandbox. Approval is server-side only: the host stores the exact source SHA-256 with approver, role, timestamp and revocation; the workflow cannot approve itself. algorithmBackend=roslyn.",
            "builtin", new VisionToolCapabilities(SupportsRoi: false, EmitsOverlay: false, Deterministic: false, ExecutionMode: VisionExecutionMode.WorkflowCore),
            Actions: [], Frames: [new(NodeImageFramePolicy.NewSpatialFrame, InputPort: "image", FrameLabel: "script output frame")])
    ];
}
