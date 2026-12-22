using System.Collections;
using System.Diagnostics;
using System.Text.Json;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Runtime;

public enum VisionNodeRuntimeOutcome
{
    Executed,
    Skipped,
    HaltedBefore
}
