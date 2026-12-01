namespace VisionStudio.Engine;

public static partial class BuiltInNodeCatalog
{
    private static NodeCatalogItem[] DeviceItems =>
    [
        new(
            "device.readTag",
            "Read Device Tag",
            "Device",
            [ExecIn],
            [
                new("value", VisionDataType.DeviceTagValue),
                new("boolValue", VisionDataType.Boolean),
                new("boolValueValid", VisionDataType.Boolean),
                new("numberValue", VisionDataType.Double),
                new("numberValueValid", VisionDataType.Boolean),
                new("integerValue", VisionDataType.Integer),
                new("integerValueValid", VisionDataType.Boolean),
                new("numberValueLossless", VisionDataType.Boolean),
                new("textValue", VisionDataType.String),
                new("hasValue", VisionDataType.Boolean),
                new("textValueValid", VisionDataType.Boolean),
                new("fromCache", VisionDataType.Boolean),
                new("readAttempts", VisionDataType.Integer),
                new("driverRoundTripMs", VisionDataType.Double),
                new("quality", VisionDataType.String),
                new("timestamp", VisionDataType.String),
                new("timestampValid", VisionDataType.Boolean),
                new("ageMs", VisionDataType.Double),
                new("isGoodQuality", VisionDataType.Boolean),
                new("diagnostics", VisionDataType.String), new("warningCount", VisionDataType.Integer), new("attemptCount", VisionDataType.Integer),
                Next
            ],
            [
                new("deviceId", "Device ID", "text", "virtual-modbus-1", Group: "Device", Description: "Non-empty device id registered in DeviceManager (max 128 chars)."),
                new("tagId", "Tag ID", "text", "trigger", Group: "Tag", Description: "Non-empty tag id on that device (max 128 chars)."),
                new("fresh", "Fresh Read", "boolean", false, Group: "Read", Description: "When true, force a device poll instead of returning a cached sample."),
                new("autoConnect", "Auto Connect", "boolean", true, Group: "Device", Description: "Connect the device automatically if it is currently disconnected."),
                new("requireGoodQuality", "Require Good Quality", "boolean", false, Group: "Read", Description: "Fail the node when the sample quality is not Good."),
                new("maxAgeMs", "Max Sample Age (ms, 0=off)", "number", 0, 0, 86400000, 100, Group: "Read", Description: "Reject samples older than this age in milliseconds; 0 disables the freshness gate. Missing, default or future timestamps are invalid and are rejected whenever this gate is enabled."),
                new("rejectNullValue", "Reject Null Value", "boolean", false, Group: "Read", Description: "Fail when the tag sample value is null after a successful read.")
            ,









                ],
            "Read a typed device tag, quality and timestamp. fromCache/readAttempts/driverRoundTripMs distinguish a cached sample from a live driver read. hasValue/textValueValid separate null from an empty string; timestampValid rejects missing/default/future timestamps from the maxAgeMs gate; integerValue preserves Int64 and numberValueLossless reports whether the Double conversion is exact. boolValueValid/numberValueValid distinguish a converted false/zero from conversion failure.",
            "builtin",
            new VisionToolCapabilities(Deterministic: false, SupportsParallel: false),
            Resources: [new("device", "deviceId")]),
        new(
            "device.writeTag",
            "Write Device Tag",
            "Device",
            [ExecIn, new("value", VisionDataType.Any, Required: false)],
            [
                new("value", VisionDataType.DeviceTagValue),
                new("boolValue", VisionDataType.Boolean),
                new("boolValueValid", VisionDataType.Boolean),
                new("numberValue", VisionDataType.Double),
                new("numberValueValid", VisionDataType.Boolean),
                new("integerValue", VisionDataType.Integer),
                new("integerValueValid", VisionDataType.Boolean),
                new("numberValueLossless", VisionDataType.Boolean),
                new("textValue", VisionDataType.String),
                new("hasValue", VisionDataType.Boolean),
                new("textValueValid", VisionDataType.Boolean),
                new("fromCache", VisionDataType.Boolean),
                new("readAttempts", VisionDataType.Integer),
                new("driverRoundTripMs", VisionDataType.Double),
                new("quality", VisionDataType.String),
                new("timestamp", VisionDataType.String),
                new("timestampValid", VisionDataType.Boolean),
                new("ageMs", VisionDataType.Double),
                new("isGoodQuality", VisionDataType.Boolean),
                new("confirmed", VisionDataType.Boolean),
                new("writeOutcome", VisionDataType.String),
                new("retryAllowed", VisionDataType.Boolean),
                new("reconciliationRequired", VisionDataType.Boolean),
                new("recoveryAction", VisionDataType.String),
                new("commandId", VisionDataType.String),
                new("expectedValue", VisionDataType.String),
                new("actualValue", VisionDataType.String),
                new("valueTolerance", VisionDataType.Double),
                new("diagnostics", VisionDataType.String), new("warningCount", VisionDataType.Integer), new("attemptCount", VisionDataType.Integer),
                Next
            ],
            [
                new("deviceId", "Device ID", "text", "virtual-modbus-1", Group: "Device", Description: "Non-empty device id registered in DeviceManager (max 128 chars)."),
                new("tagId", "Tag ID", "text", "statusText", Group: "Tag", Description: "Non-empty tag id on that device (max 128 chars)."),
                new("valueType", "Fallback Type", "select", "String", Options: [new("Boolean", "Boolean"), new("Integer", "Integer"), new("Double", "Double"), new("String", "String")], Group: "Fallback", Description: "How the fallback value text is parsed when no value input is connected: boolean, integer, double or string.") { OverriddenByPorts = ["value"] },
                new("fallbackValue", "Fallback Value", "text", "Vision OK", Group: "Fallback", Description: "Used only when the optional Any input is not connected.") { OverriddenByPorts = ["value"] },
                new("autoConnect", "Auto Connect", "boolean", true, Group: "Device", Description: "Connect the device first when it is disconnected."),
                new("valueTolerance", "Read-back Tolerance", "number", 1e-9, 0, 1000000, 1e-9, Group: "Verification", Description: "Absolute tolerance for Double read-back comparison. Boolean, Integer (Int64) and String require exact equality; Good quality is always required for confirmed=true."),
                new("requireConfirmation", "Require Confirmation", "boolean", false, Group: "Verification",
                    Description: "When true, a write whose read-back differs (wrong value or bad quality) fails the node with device.writeTag.unconfirmed instead of succeeding with confirmed=false. Unconfirmed and outcomeUnknown writes expose reconciliationRequired=true/recoveryAction=manual-intent and are never automatically retried.")
            ,






                ],
            "Write a typed device tag and read it back inside one command critical section, so a competing write cannot land between the write and verification. Connected input overrides both fallback parameters. Int64 inputs retain their integer precision and numeric conversions reject non-finite values. retryAllowed is always false. writeOutcome is confirmed, unconfirmed, or outcomeUnknown; unconfirmed/unknown writes set reconciliationRequired=true and recoveryAction=manual-intent so the existing action-intent recovery path requires audited manual reconciliation. requireConfirmation turns an unconfirmed write into a failure. Conversion validity ports describe the read-back sample.",
            "builtin",
            new VisionToolCapabilities(Deterministic: false, SupportsParallel: false, SupportsRunNode: false),
            Actions: [new(NodeActionKind.DeviceWrite, NodeActionCompletion.Synchronous)],
            Resources: [new("device", "deviceId")]),
        // ===== 自定义协议通信（2026-10-26 · 缺口分析 P0-7）：私有 TCP / UDP / 串口协议 =====
        new(
            "device.tcpRequest",
            "TCP Request",
            "Device",
            [ExecIn, new("payload", VisionDataType.String, Required: false)],
            [
                new("response", VisionDataType.String),
                new("responseHex", VisionDataType.String),
                new("bytesRead", VisionDataType.Integer),
                new("matched", VisionDataType.Boolean),
                new("matchEvaluated", VisionDataType.Boolean),
                new("matchOn", VisionDataType.String),
                new("endpoint", VisionDataType.String),
                new("connectMs", VisionDataType.Double),
                new("sendMs", VisionDataType.Double),
                new("readMs", VisionDataType.Double),
                new("elapsedMs", VisionDataType.Double),
                new("requestId", VisionDataType.String),
                new("requestState", VisionDataType.String),
                new("sequence", VisionDataType.Integer),
                new("sequenceFormat", VisionDataType.String),
                new("automaticRetry", VisionDataType.Boolean),
                new("trailingBytes", VisionDataType.Integer, Required: false),
                new("trailingHex", VisionDataType.String, Required: false),
                new("diagnostics", VisionDataType.String),
                Next
            ],
            [
                new("deviceId", "Device ID", "text", "tcp-1", Group: "Device", Description: "Logical device name used for the dispatch permit and audit trail (max 128 chars); it is not the network address."),
                new("host", "Host", "text", "127.0.0.1", Group: "Endpoint", Description: "Peer host name or IPv4 address."),
                new("port", "Port", "number", 5000, 1, 65535, 1, Group: "Endpoint", Description: "Peer TCP port (1-65535)."),
                new("timeoutMs", "Timeout", "number", 1000, 50, 60000, 50, Unit: "ms", Group: "Endpoint", Description: "Overall budget for connect + send + read. On expiry the connection is closed and the node fails; the request may already have reached the peer, so verify device state before retrying."),
                new("interByteTimeoutMs", "Inter-byte Timeout", "number", 1000, 10, 60000, 10, Unit: "ms", Group: "Endpoint", Description: "Maximum silence between response bytes. A partial frame that stalls fails as incomplete; total timeoutMs remains the overall budget."),
                new("payload", "Request Payload", "textarea", "", Group: "Request", Description: "Bytes to send. Overridden by the payload input port. Compose dynamic payloads with value.string first.") { OverriddenByPorts = ["payload"] },
                new("payloadEncoding", "Payload Encoding", "select", "text", Options: [new("Text (UTF-8)", "text"), new("Hex", "hex")], Group: "Request", Description: "text sends the UTF-8 bytes of the payload; hex parses pairs such as '02 31 0D' (spaces, '-' and ':' are ignored)."),
                new("sendTerminator", "Send Terminator", "select", "none", Options: [new("None", "none"), new("CR", "cr"), new("LF", "lf"), new("CRLF", "crlf")], Group: "Request", Description: "Bytes appended after the payload."),
                new("sequenceFormat", "Correlation Sequence", "select", "none", Options: [new("None (legacy)", "none"), new("ASCII decimal", "ascii"), new("ASCII hex32", "hex"), new("Binary uint16 LE", "binary2"), new("Binary uint32 LE", "binary4")], Group: "Request", Description: "Appends a process-unique request sequence, or substitutes {sequence}. A reply must echo it in the same representation; mismatched/old replies are never accepted. Automatic retry after send is forbidden."),
                new("readMode", "Read Mode", "select", "untilTerminator", Options: [new("Until terminator", "untilTerminator"), new("Fixed length", "fixedLength"), new("No reply", "none")], Group: "Response", Description: "How the reply is delimited. No reply sends the request and returns immediately with matched=false/matchEvaluated=false; expectPattern and requireMatch must be disabled."),
                new("readTerminator", "Read Terminator", "select", "crlf", Options: [new("CR", "cr"), new("LF", "lf"), new("CRLF", "crlf")], Group: "Response", VisibleWhen: new("readMode", ["untilTerminator"]), Description: "Reply terminator. The first complete frame is returned; bytes after its terminator in the same read are reported as trailingBytes/trailingHex instead of being concatenated into the response."),
                new("readLength", "Read Length", "number", 0, 0, 65535, 1, Group: "Response", VisibleWhen: new("readMode", ["fixedLength"]), Description: "Exact reply length in bytes; must be greater than 0 in fixed-length mode. A short reply fails instead of returning half a frame."),
                new("maxResponseBytes", "Max Response Bytes", "number", 4096, 16, 1048576, 1, Group: "Response", Description: "Hard reply cap. Exceeding it fails the node instead of silently truncating."),
                new("expectPattern", "Expect Pattern", "text", "", Group: "Validation", Description: "Optional .NET regular expression evaluated against the reply text (100 ms budget). Empty disables the check."),
                new("requireMatch", "Require Match", "boolean", false, Group: "Validation", Description: "When true a reply that does not match expectPattern fails the node; when false it only sets matched=false."),
                new("ignoreCase", "Ignore Case", "boolean", false, Group: "Validation", Description: "Case-insensitive expectPattern matching."),
                new("responseSequenceOffset", "Sequence Field Offset (-1=search)", "number", -1, -1, 65535, 1, Unit: "bytes", Group: "Profile", Description: "Exact zero-based byte offset of the correlation sequence in the reply. -1 keeps the legacy search-anywhere echo; a fixed offset requires sequenceFormat other than none and compares only that field instead of scanning the whole reply.")
                ],
            "Talk to devices that only speak a private TCP protocol (scanners, light controllers, torque tools). One connection per request: connect, send, read per readMode, close. The request may be binary (payloadEncoding=hex) and the reply is exposed both as UTF-8 text and as hex. untilTerminator returns the first complete frame and reports any trailing bytes from the same read instead of gluing multiple frames together. responseSequenceOffset locates the correlation sequence at an exact byte offset instead of a whole-reply substring search. Responses are capped by maxResponseBytes; timeouts close the connection and fail with a message that states the request may already have reached the peer. The dispatch is guarded by the device ownership permit for deviceId, so a released lease blocks the send.",
            "builtin",
            new VisionToolCapabilities(Deterministic: false, SupportsParallel: false, SupportsRunNode: false),
            Actions: [new(NodeActionKind.DeviceWrite, NodeActionCompletion.Synchronous)],
            Resources: [new("device", "deviceId")]),
        new(
            "device.udpMessage",
            "UDP Message",
            "Device",
            [ExecIn, new("payload", VisionDataType.String, Required: false)],
            [
                new("response", VisionDataType.String),
                new("responseHex", VisionDataType.String),
                new("bytesRead", VisionDataType.Integer),
                new("matched", VisionDataType.Boolean),
                new("matchEvaluated", VisionDataType.Boolean),
                new("matchOn", VisionDataType.String),
                new("endpoint", VisionDataType.String),
                new("connectMs", VisionDataType.Double),
                new("sendMs", VisionDataType.Double),
                new("readMs", VisionDataType.Double),
                new("elapsedMs", VisionDataType.Double),
                new("requestId", VisionDataType.String),
                new("requestState", VisionDataType.String),
                new("sequence", VisionDataType.Integer),
                new("sequenceFormat", VisionDataType.String),
                new("automaticRetry", VisionDataType.Boolean),
                new("trailingBytes", VisionDataType.Integer, Required: false),
                new("trailingHex", VisionDataType.String, Required: false),
                new("warningCount", VisionDataType.Integer),
                new("warnings", VisionDataType.String),
                new("diagnostics", VisionDataType.String),
                Next
            ],
            [
                new("deviceId", "Device ID", "text", "udp-1", Group: "Device", Description: "Logical device name used for the dispatch permit and audit trail (max 128 chars)."),
                new("host", "Host", "text", "127.0.0.1", Group: "Endpoint", Description: "Peer host name or IPv4 address."),
                new("port", "Port", "number", 5001, 1, 65535, 1, Group: "Endpoint", Description: "Peer UDP port (1-65535)."),
                new("timeoutMs", "Timeout", "number", 1000, 50, 60000, 50, Unit: "ms", Group: "Endpoint", Description: "Budget for sending and for waiting for the reply datagram."),
                new("payload", "Payload", "textarea", "", Group: "Request", Description: "Datagram contents. Overridden by the payload input port.") { OverriddenByPorts = ["payload"] },
                new("payloadEncoding", "Payload Encoding", "select", "text", Options: [new("Text (UTF-8)", "text"), new("Hex", "hex")], Group: "Request", Description: "text sends UTF-8 bytes; hex parses pairs such as '02 31 0D'."),
                new("sendTerminator", "Send Terminator", "select", "none", Options: [new("None", "none"), new("CR", "cr"), new("LF", "lf"), new("CRLF", "crlf")], Group: "Request", Description: "Bytes appended after the payload."),
                new("sequenceFormat", "Correlation Sequence", "select", "ascii", Options: [new("None (legacy)", "none"), new("ASCII decimal", "ascii"), new("ASCII hex32", "hex"), new("Binary uint16 LE", "binary2"), new("Binary uint32 LE", "binary4")], Group: "Request", Description: "Appends a process-unique request sequence, or substitutes {sequence}, and is on by default. A reply must echo it in the same representation; mismatched/old replies are discarded until the budget expires. none is an explicit legacy protocol mode: it warns, marks the accepted reply responseUncorrelated and never claims a confirmed correlation. Automatic retry after send is forbidden."),
                new("expectReply", "Expect Reply", "boolean", true, Group: "Response", Description: "When true the node waits for one correlated reply datagram within timeoutMs; when false it only sends and reports matched=false/matchEvaluated=false. Response matching parameters must be disabled."),
                new("allowUncorrelatedReply", "Allow Uncorrelated Reply", "boolean", false, Group: "Response", Description: "Legacy escape hatch for sequenceFormat=none: accepts the first reply datagram even though it cannot be correlated to this request, and reports requestState=responseUncorrelated with a warning instead of a confirmed response. Only enable for a peer that is the sole sender on the socket."),
                new("maxResponseBytes", "Max Response Bytes", "number", 4096, 16, 1048576, 1, Group: "Response", Description: "Hard reply datagram cap. Oversized datagrams fail with their actual length and are never truncated."),
                new("expectPattern", "Expect Pattern", "text", "", Group: "Validation", Description: "Optional regular expression over the reply text; empty disables it."),
                new("requireMatch", "Require Match", "boolean", false, Group: "Validation", Description: "Fail when the reply does not match expectPattern instead of only reporting matched=false."),
                new("ignoreCase", "Ignore Case", "boolean", false, Group: "Validation", Description: "Case-insensitive expectPattern matching.")
                ],
            "Send one UDP datagram to a private-protocol device and optionally wait for a single reply datagram. Same payload encoding, terminator and expectPattern semantics as TCP Request, but no connection state: suitable for broadcast-style devices and simple ASCII protocols over Ethernet. Correlation is on by default (sequenceFormat=ascii): only a reply echoing the request sequence is accepted and reported as responseConfirmed. sequenceFormat=none is an explicit legacy mode that warns and reports an accepted reply as responseUncorrelated instead of claiming confirmation.",
            "builtin",
            new VisionToolCapabilities(Deterministic: false, SupportsParallel: false, SupportsRunNode: false),
            Actions: [new(NodeActionKind.DeviceWrite, NodeActionCompletion.Synchronous)],
            Resources: [new("device", "deviceId")]),
        new(
            "device.serialPort",
            "Serial Request",
            "Device",
            [ExecIn, new("payload", VisionDataType.String, Required: false)],
            [
                new("response", VisionDataType.String),
                new("responseHex", VisionDataType.String),
                new("bytesRead", VisionDataType.Integer),
                new("matched", VisionDataType.Boolean),
                new("matchEvaluated", VisionDataType.Boolean),
                new("matchOn", VisionDataType.String),
                new("endpoint", VisionDataType.String),
                new("connectMs", VisionDataType.Double),
                new("sendMs", VisionDataType.Double),
                new("readMs", VisionDataType.Double),
                new("elapsedMs", VisionDataType.Double),
                new("requestId", VisionDataType.String),
                new("requestState", VisionDataType.String),
                new("sequence", VisionDataType.Integer),
                new("sequenceFormat", VisionDataType.String),
                new("automaticRetry", VisionDataType.Boolean),
                new("trailingBytes", VisionDataType.Integer, Required: false),
                new("trailingHex", VisionDataType.String, Required: false),
                new("profileValid", VisionDataType.Boolean, Required: false),
                new("profileErrors", VisionDataType.String, Required: false),
                new("diagnostics", VisionDataType.String),
                Next
            ],
            [
                new("deviceId", "Device ID", "text", "serial-1", Group: "Device", Description: "Logical device name used for the dispatch permit and audit trail (max 128 chars)."),
                new("portName", "Port Name", "text", "COM1", Group: "Endpoint", Description: "Serial port name such as COM3."),
                new("baudRate", "Baud Rate", "number", 9600, 50, 4000000, 1, Group: "Endpoint", Description: "Baud rate (50-4000000)."),
                new("dataBits", "Data Bits", "number", 8, 5, 8, 1, Group: "Endpoint", Description: "Data bits (5-8)."),
                new("parity", "Parity", "select", "none", Options: [new("None", "none"), new("Odd", "odd"), new("Even", "even"), new("Mark", "mark"), new("Space", "space")], Group: "Endpoint", Description: "Parity mode."),
                new("stopBits", "Stop Bits", "select", "one", Options: [new("1", "one"), new("1.5", "onePointFive"), new("2", "two")], Group: "Endpoint", Description: "Stop bits."),
                new("dtrEnable", "DTR", "boolean", false, Group: "Endpoint", Description: "Assert DTR while the port is open; some RS-485 converters need it."),
                new("rtsEnable", "RTS", "boolean", false, Group: "Endpoint", Description: "Assert RTS while the port is open; no handshake is used."),
                new("timeoutMs", "Timeout", "number", 1000, 50, 60000, 50, Unit: "ms", Group: "Endpoint", Description: "Budget for write + read. On expiry the port is closed and the node fails; the command may already have reached the device."),
                new("interByteTimeoutMs", "Inter-byte Timeout", "number", 1000, 10, 60000, 10, Unit: "ms", Group: "Endpoint", Description: "Maximum silence between response bytes. Distinguishes no response from a stalled partial frame; the input buffer is discarded before sending."),
                new("payload", "Request Payload", "textarea", "", Group: "Request", Description: "Bytes to send. Overridden by the payload input port.") { OverriddenByPorts = ["payload"] },
                new("payloadEncoding", "Payload Encoding", "select", "text", Options: [new("Text (UTF-8)", "text"), new("Hex", "hex")], Group: "Request", Description: "text sends UTF-8 bytes; hex parses pairs such as '02 31 0D'."),
                new("sendTerminator", "Send Terminator", "select", "crlf", Options: [new("None", "none"), new("CR", "cr"), new("LF", "lf"), new("CRLF", "crlf")], Group: "Request", Description: "Bytes appended after the payload; CRLF matches most ASCII instruments."),
                new("sequenceFormat", "Correlation Sequence", "select", "none", Options: [new("None (legacy)", "none"), new("ASCII decimal", "ascii"), new("ASCII hex32", "hex"), new("Binary uint16 LE", "binary2"), new("Binary uint32 LE", "binary4")], Group: "Request", Description: "Appends a process-unique request sequence, or substitutes {sequence}. A reply must echo it in the same representation; mismatched/old replies are never accepted. Automatic retry after send is forbidden."),
                new("readMode", "Read Mode", "select", "untilTerminator", Options: [new("Until terminator", "untilTerminator"), new("Fixed length", "fixedLength"), new("No reply", "none")], Group: "Response", Description: "How the reply is delimited."),
                new("readTerminator", "Read Terminator", "select", "crlf", Options: [new("CR", "cr"), new("LF", "lf"), new("CRLF", "crlf")], Group: "Response", VisibleWhen: new("readMode", ["untilTerminator"]), Description: "Reply terminator; stripped from the response."),
                new("readLength", "Read Length", "number", 0, 0, 65535, 1, Group: "Response", VisibleWhen: new("readMode", ["fixedLength"]), Description: "Exact reply length in bytes; must be greater than 0 in fixed-length mode."),
                new("maxResponseBytes", "Max Response Bytes", "number", 4096, 16, 1048576, 1, Group: "Response", Description: "Hard reply cap; exceeding it fails instead of truncating."),
                new("expectPattern", "Expect Pattern", "text", "", Group: "Validation", Description: "Optional .NET regular expression evaluated using matchOn (100 ms budget). Empty disables the check."),
                new("matchOn", "Match Representation", "select", "text", Options: [new("UTF-8 text", "text"), new("Raw bytes (Latin-1)", "binary"), new("Hex bytes", "hex")], Group: "Validation", Description: "text matches decoded UTF-8, binary preserves each raw byte as one Latin-1 character, and hex matches the uppercase spaced byte representation."),
                new("requireMatch", "Require Match", "boolean", false, Group: "Validation", Description: "When true a reply that does not match expectPattern fails the node; when false it only sets matched=false."),
                new("ignoreCase", "Ignore Case", "boolean", false, Group: "Validation", Description: "Case-insensitive expectPattern matching."),
                new("responsePrefixHex", "Response Prefix (hex)", "text", "", Group: "Profile", Description: "Optional fixed prefix the reply must start with, written as hex bytes (e.g. '02 41'). Empty disables the prefix check."),
                new("responseSuffixHex", "Response Suffix (hex)", "text", "", Group: "Profile", Description: "Optional fixed suffix the reply must end with, written as hex bytes. Empty disables the suffix check."),
                new("responseFrameLength", "Response Frame Length (0=any)", "number", 0, 0, 65535, 1, Unit: "bytes", Group: "Profile", Description: "Exact reply length after the terminator is stripped. 0 disables the length check."),
                new("responseChecksum", "Response Checksum", "select", "none", Options: [new("None", "none"), new("XOR8", "xor8"), new("Sum8", "sum8"), new("CRC-16/MODBUS (LE)", "crc16modbus")], Group: "Profile", Description: "Checksum over the bytes between prefix and checksum; the checksum is the last 1 (xor8/sum8) or 2 (crc16) bytes before the suffix."),
                new("responseSequenceOffset", "Sequence Field Offset (-1=search)", "number", -1, -1, 65535, 1, Unit: "bytes", Group: "Profile", Description: "Exact zero-based byte offset of the correlation sequence in the reply. -1 keeps the legacy search-anywhere behaviour; a fixed offset requires sequenceFormat other than none.")
                ],
            "Talk to RS-232/485 devices that only speak a private ASCII or binary protocol (light controllers, handheld scanners, torque tools): open the port, send, read per readMode, close — the port is not held between requests so a stuck recipe cannot block the station. Same payload encoding, terminator and expectPattern semantics as TCP Request. Optional fixed response profile: prefix/suffix, exact frame length, XOR8/Sum8/CRC-16-MODBUS checksum and a fixed sequence-field offset instead of a search-anywhere echo. UnauthorizedAccessException is reported as 'port held by another program'. Because the .NET serial stream ignores cancellation, replies are read byte by byte with ReadTimeout and a cancellation check between bytes; on timeout the port is closed and the reader is given a bounded grace period before disposal.",
            "builtin",
            new VisionToolCapabilities(Deterministic: false, SupportsParallel: false, SupportsRunNode: false),
            Actions: [new(NodeActionKind.DeviceWrite, NodeActionCompletion.Synchronous)],
            Resources: [new("device", "deviceId")]),
        new(
            "device.waitTag",
            "Wait Device Tag",
            "Device",
            [ExecIn, new("armed", VisionDataType.Boolean, Required: false)],
            [
                new("value", VisionDataType.DeviceTagValue),
                new("boolValue", VisionDataType.Boolean),
                new("boolValueValid", VisionDataType.Boolean),
                new("numberValue", VisionDataType.Double),
                new("numberValueValid", VisionDataType.Boolean),
                new("textValue", VisionDataType.String),
                new("quality", VisionDataType.String),
                new("timestamp", VisionDataType.String),
                new("matched", VisionDataType.Boolean),
                new("timedOut", VisionDataType.Boolean),
                new("conditionHeld", VisionDataType.Boolean),
                new("resultValid", VisionDataType.Boolean),
                new("armed", VisionDataType.Boolean),
                new("qualityRejectedCount", VisionDataType.Integer),
                new("qualityLossPolicy", VisionDataType.String),
                new("edgeBaselineResets", VisionDataType.Integer),
                new("attempts", VisionDataType.Integer),
                new("lastReadMs", VisionDataType.Double),
                new("queueWaitMs", VisionDataType.Double),
                new("timeoutStage", VisionDataType.String),
                new("waitMs", VisionDataType.Double), new("diagnostics", VisionDataType.String), Next
            ],
            [
                new("deviceId", "Device ID", "text", "virtual-modbus-1", Group: "Device", Description: "Device identifier."),
                new("tagId", "Tag ID", "text", "trigger", Group: "Tag", Description: "Tag / PLC address to wait on."),
                new("operator", "Condition", "select", "True", Options: [new("True", "True"), new("False", "False"), new("==", "=="), new("!=", "!="), new(">", ">"), new(">=", ">="), new("<", "<"), new("<=", "<=")], Group: "Condition", Description: "Comparison operator for the wait condition."),
                new("compareValue", "Compare Value", "text", "1", Group: "Condition", Description: "Ignored for True/False. Integer tags compare in decimal arithmetic to preserve Int64 precision; double comparisons require finite numbers; text equality ignores case.", VisibleWhen: new("operator", ["==", "!=", ">", ">=", "<", "<="])),
                new("timeoutMs", "Timeout", "number", 5000, 50, 120000, 50, Unit: "ms", Group: "Wait", Description: "Timeout in milliseconds for the operation."),
                new("pollMs", "Poll Interval", "number", 25, 10, 5000, 5, Unit: "ms", Group: "Wait", Description: "Integer polling interval in milliseconds; cannot exceed Timeout."),
                new("readTimeoutMs", "Read Timeout (0=off)", "number", 0, 0, 120000, 10, Unit: "ms", Group: "Wait", Description: "Bound each driver read independently. 0 disables the per-read bound; a slow or cancellation-ignoring driver then fails at the overall timeout instead of hanging the node."),
                new("autoConnect", "Auto Connect", "boolean", true, Group: "Device", Description: "Connect the device/robot automatically when needed."),
                new("triggerMode", "Trigger", "select", "Level", Options:
                [
                    new("Level", "Level"),
                    new("Rising", "Rising"),
                    new("Falling", "Falling")
                ], Group: "Condition", Description: "Level waits while the condition is true. Rising waits for false-to-true and Falling for true-to-false. The first sample is always baseline-only; connect armed=true to enable edge observation from that baseline."),
                new("stableMs", "Stable Hold", "number", 0, 0, 120000, 1, Unit: "ms", Group: "Wait", Description: "The armed condition must stay true for this long. 0 accepts the first qualifying sample. Cannot exceed Timeout."),
                new("qualityMode", "Accepted Quality", "select", "Any", Options:
                [
                    new("Any", "Any"),
                    new("Good", "Good"),
                    new("Good or Uncertain", "GoodOrUncertain")
                ], Group: "Condition", Description: "Samples outside the accepted quality do not match, do not move the edge memory, and do not count toward the stable hold. GoodOrUncertain explicitly allows Uncertain to count toward stableMs."),
                new("qualityLossPolicy", "Quality Loss Policy", "select", "resetHold", Options: [new("Reset stable hold and edge baseline", "resetHold"), new("Fail immediately", "fail")], Group: "Condition", Description: "resetHold clears stableMs and resets the edge baseline, so false→Bad→true never forms a rising edge across a quality gap; fail aborts on the first rejected quality. Both increment qualityRejectedCount."),
                new("onTimeout", "On Timeout", "select", "Fail", Options:
                [
                    new("Fail the node", "Fail"),
                    new("Continue unmatched", "Continue")
                ], Group: "Wait", Description: "Fail throws the existing timeout error. Continue succeeds with matched=false, timedOut=true, resultValid=false and conditionHeld describing the last accepted sample so a downstream branch cannot mistake it for a trigger.")
            ,



                ],
            "Poll a device tag until a condition/edge has held for the requested duration or timeout. Edge modes use the first sample only as a baseline; a rejected-quality sample resets both the stable hold and the edge baseline so false→Bad→true cannot fabricate a rising edge. readTimeoutMs bounds each driver read so a cancellation-ignoring driver cannot hang the node. Diagnostics report attempts, queue wait, last driver read time and the timeout stage (read/read-timeout/wait/quality/armed-wait/stable-hold). Timeout Continue returns matched=false, timedOut=true and resultValid=false while retaining the last sample.",
            "builtin",
            new VisionToolCapabilities(Deterministic: false, SupportsParallel: false),
            Resources: [new("device", "deviceId")]),
        new(
            "device.writeVisionResult",
            "Write Vision Result",
            "Device",
            [ExecIn, new("pass", VisionDataType.Boolean), new("x", VisionDataType.Double, Required: false), new("y", VisionDataType.Double, Required: false), new("r", VisionDataType.Double, Required: false), new("sequence", VisionDataType.Integer, Required: false), new("resultId", VisionDataType.String, Required: false)],
            [new("written", VisionDataType.Boolean), new("writeOutcome", VisionDataType.String), new("writeConfirmed", VisionDataType.Boolean), new("pass", VisionDataType.Boolean), new("x", VisionDataType.Double, Required: false), new("y", VisionDataType.Double, Required: false), new("r", VisionDataType.Double, Required: false),
                new("xWritten", VisionDataType.Boolean), new("yWritten", VisionDataType.Boolean), new("rWritten", VisionDataType.Boolean), new("tagsWritten", VisionDataType.Integer),
                new("resultSequence", VisionDataType.Integer), new("resultSequenceTag", VisionDataType.String, Required: false),
                new("resultSequenceSource", VisionDataType.String), new("sequencePersisted", VisionDataType.Boolean),
                new("previousReadyObserved", VisionDataType.Boolean), new("previousAckObserved", VisionDataType.Boolean, Required: false),
                new("previousWaitMs", VisionDataType.Double), new("diagnostics", VisionDataType.String), Next],
            [
                new("deviceId", "Device ID", "text", "virtual-modbus-1", Group: "Device", Description: "Non-empty device id registered in DeviceManager (max 128 chars)."),
                new("resultReadyTag", "Result Ready Tag", "text", "resultReady", Group: "Mapping", Description: "Ready/handshake tag written 0 before the payload and 1 after it."),
                new("resultOkTag", "Result OK Tag", "text", "resultOk", Group: "Mapping", Description: "Tag receiving the pass (OK/NG) boolean."),
                new("xTag", "X Tag", "text", "resultX", Group: "Mapping", Description: "Tag receiving the X coordinate; empty disables that write."),
                new("yTag", "Y Tag", "text", "resultY", Group: "Mapping", Description: "Tag receiving the Y coordinate; empty disables that write."),
                new("rTag", "R Tag", "text", "resultR", Group: "Mapping", Description: "Tag receiving the rotation R in degrees; empty disables that write."),
                new("xValidTag", "X Validity Tag", "text", "", Group: "Mapping", Description: "Optional PLC tag for the X validity flag. True when an upstream X value was written; false for skipped, disabled or substituted X."),
                new("yValidTag", "Y Validity Tag", "text", "", Group: "Mapping", Description: "Optional PLC tag for the Y validity flag. True when an upstream Y value was written; false for skipped, disabled or substituted Y."),
                new("rValidTag", "R Validity Tag", "text", "", Group: "Mapping", Description: "Optional PLC tag for the R validity flag. True when an upstream R value was written; false for skipped, disabled or substituted R."),
                new("resultSequenceTag", "Result Sequence Tag", "text", "", Group: "Mapping", Description: "Optional PLC tag carrying the result sequence. When configured, the host allocates a persistent incrementing sequence; an explicit sequence input overrides it. Reusing the same resultId reuses the same sequence. The tag is cleared to 0 before payload and set to the new sequence before Ready=1."),
                new("sequenceKey", "Sequence ID Key", "text", "", Group: "Mapping", Description: "Optional stable result id used for idempotent sequence allocation when no resultId input is connected. The same key always returns the same sequence; leave empty to allocate a fresh persisted sequence per execution."),
                new("resultAckTag", "Result Ack Tag", "text", "", Group: "Mapping", Description: "Optional PLC acknowledgement tag. When set, both Ready and Ack must be false before the previous result is considered consumed."),
                new("waitForPreviousResult", "Wait For Previous Result", "boolean", true, Group: "Handshake", Description: "Read Ready (and optional Ack) before writing and refuse to overwrite a result the PLC has not consumed."),
                new("previousResultTimeoutMs", "Previous Result Timeout ms", "number", 1000, 0, 60000, 50, Group: "Handshake", Description: "How long to wait for the previous Ready/Ack handshake to clear before failing without writing payload."),
                new("autoConnect", "Auto Connect", "boolean", true, Group: "Device", Description: "Connect the device first when it is disconnected.")
            ,







                new("missingCoordinatePolicy", "Missing Coordinate Policy", "select", "skip", Group: "Coordinates", Options: [new("Skip Coordinate", "skip"), new("Fail Entire Write", "fail"), new("Write Zero", "zero")],
                    Description: "When a coordinate tag is set but its input is not connected, skip and zero require the corresponding validity tag so a substituted value cannot be mistaken for a real coordinate. An empty tag always disables the field."),




                ],
            "Writes in order Ready=0, optional resultSequenceTag=0, OK/NG and enabled coordinates, configured coordinate validity flags, optional new result sequence, Ready=1. Success reports writeOutcome=published/writeConfirmed=true. A missing input is skipped, rejected, or written as zero according to the policy; skip/zero require a validity tag. Duplicate or invalid tags are rejected before writing. Result sequences are allocated by the host and persisted across restarts; a stable resultId makes retries reuse the same sequence instead of repeating or advancing it. Any payload failure triggers bounded best-effort compensation (Ready=0 and all validity flags=false) followed by a readback that verifies the tags actually cleared; never a sequence retry. Failure data carries writeOutcome (readyPublishUnknown when the Ready=1 write outcome is unknown), compensationConfirmed and compensationReadback, so an unconfirmed frame is explicit. tagsWritten includes both Ready writes and both sequence writes when configured.",
            "builtin",
            new VisionToolCapabilities(Deterministic: false, SupportsParallel: false, SupportsRunNode: false),
            Actions: [new(NodeActionKind.DeviceWrite, NodeActionCompletion.Synchronous)],
            Resources: [new("device", "deviceId")]),
        new(
            "robot.currentPose",
            "Robot Current Pose",
            "Robot",
            [ExecIn],
            [
                new("pose", VisionDataType.CoordinatePose2D),
                new("busy", VisionDataType.Boolean),
                new("inPosition", VisionDataType.Boolean),
                new("targetReady", VisionDataType.Boolean),
                new("execute", VisionDataType.Boolean),
                new("complete", VisionDataType.Boolean),
                new("handshakeError", VisionDataType.Boolean),
                new("ack", VisionDataType.Boolean),
                new("state", VisionDataType.String),
                new("connection", VisionDataType.String),
                new("error", VisionDataType.String),
                new("x", VisionDataType.Double),
                new("y", VisionDataType.Double),
                new("thetaDeg", VisionDataType.Double),
                new("hasError", VisionDataType.Boolean),
                new("lastUpdated", VisionDataType.String),
                new("dataAgeMs", VisionDataType.Double),
                new("dataFresh", VisionDataType.Boolean),
                new("autoConnected", VisionDataType.Boolean),
                new("connectionReason", VisionDataType.String),
                new("simulated", VisionDataType.Boolean),
                new("driver", VisionDataType.String),
                new("commandId", VisionDataType.Integer),
                new("diagnostics", VisionDataType.String), new("warningCount", VisionDataType.Integer), new("attemptCount", VisionDataType.Integer),
                Next
            ],
            [
                new("robotId", "Robot ID", "text", "virtual-abb-1", Group: "Robot", Description: "Non-empty robot id (max 128 chars)."),
                new("autoConnect", "Auto Connect", "boolean", false, Group: "Robot", Description: "Off by default: reading a pose must not open a motion connection in production. Enable only for read-only diagnostics that may connect."),
                new("requireInPosition", "Require In Position", "boolean", false, Group: "Gates", Description: "Fail when the robot does not report InPosition."),
                new("requireNoError", "Require No Error", "boolean", false, Group: "Gates", Description: "Fail when the robot reports a handshake or device error."),
                new("expectedFrame", "Expected Frame (empty=any)", "text", "", Group: "Gates", Description: "When non-empty, fail if the reported pose frame does not match exactly."),
                new("maxDataAgeMs", "Max Data Age (ms, 0=off)", "number", 0, 0, 3600000, 100, Unit: "ms", Group: "Freshness", Description: "Reject missing/future timestamps or snapshots older than this age. 0 disables the age gate but timestamp validity is still enforced."),
                new("maxPoseAgeMs", "Max Pose Age (ms, 0=inherit)", "number", 0, 0, 3600000, 100, Unit: "ms", Group: "Freshness", Description: "Separate age gate for the pose snapshot. 0 inherits Max Data Age. Handshake age is checked independently."),
                new("maxHandshakeAgeMs", "Max Handshake Age (ms, 0=inherit)", "number", 0, 0, 3600000, 100, Unit: "ms", Group: "Freshness", Description: "Separate age gate for the handshake signals. 0 inherits Max Data Age. Command ids and handshake timestamps must not move backwards between reads.")
            ,






                ],
            "Read the current planar robot pose and neutral handshake state from RobotManager with id validation and diagnostics. Pose and handshake freshness are validated independently, handshake command ids/timestamps must not move backwards, and autoConnect defaults off so a read does not open a motion connection. Vendor protocol objects remain outside Workflow Core.",
            "builtin",
            new VisionToolCapabilities(Deterministic: false, SupportsParallel: false),
            Resources: [new("robot", "robotId")]),
        new(
            "robot.executeTarget",
            "Execute Robot Target",
            "Robot",
            [ExecIn, new("target", VisionDataType.RobotTarget2D)],
            [
                new("target", VisionDataType.RobotTarget2D),
                new("currentPose", VisionDataType.CoordinatePose2D),
                new("commandId", VisionDataType.Integer),
                new("accepted", VisionDataType.Boolean),
                new("completed", VisionDataType.Boolean),
                new("acknowledged", VisionDataType.Boolean),
                new("commandOutcome", VisionDataType.String),
                new("inPosition", VisionDataType.Boolean),
                new("state", VisionDataType.String),
                new("traceId", VisionDataType.String),
                new("attempts", VisionDataType.Integer),
                new("failureKind", VisionDataType.String),
                new("simulated", VisionDataType.Boolean),
                new("driver", VisionDataType.String),
                new("workspaceChecked", VisionDataType.Boolean),
                new("positionTolerance", VisionDataType.Double),
                new("angleTolerance", VisionDataType.Double),
                new("diagnostics", VisionDataType.String), new("warningCount", VisionDataType.Integer), new("attemptCount", VisionDataType.Integer),
                Next
            ],
            [
                new("robotId", "Robot ID", "text", "virtual-abb-1", Group: "Robot", Description: "Robot device identifier."),
                new("action", "Action", "select", "Handshake", Options: [new("Industrial Handshake", "Handshake"), new("Move", "Move"), new("Send Target Only", "SendTarget")], Group: "Command", Description: "Robot motion / action verb."),
                new("autoConnect", "Auto Connect", "boolean", true, Group: "Command", Description: "Connect the device/robot automatically when needed."),
                new("waitForInPosition", "Wait For Complete", "boolean", true, Group: "Completion", VisibleWhen: new("action", ["Handshake", "Move"]), Description: "Block until the robot reports in-position."),
                new("timeoutMs", "Timeout", "number", 5000, 50, 120000, 50, Unit: "ms", Group: "Completion", VisibleWhen: new("action", ["Handshake", "Move"]), Description: "Timeout in milliseconds for the operation."),
                new("maxRetries", "Max Retries", "number", 1, 0, 10, 1, Group: "Handshake", VisibleWhen: new("action", ["Handshake"]), Description: "Retries are allowed only before Move/Execute is entered. Once execution may have started, timeout/error never resends the target."),
                new("retryDelayMs", "Retry Delay", "number", 100, 0, 10000, 10, Unit: "ms", Group: "Handshake", VisibleWhen: new("action", ["Handshake"]), Description: "Delay between retries in milliseconds."),
                new("autoAck", "Auto Ack", "boolean", true, Group: "Handshake", VisibleWhen: new("action", ["Handshake"]), Description: "Ack only a connected, non-busy, command-matched Complete transition. Error/Faulted states are never acknowledged and cannot continue downstream."),
                new("allowSimulatedRobot", "Allow Simulated Robot", "boolean", false, Group: "Safety",
                    Description: "Off by default: dispatching motion to a simulated adapter fails before the driver is touched. Enable only on an explicit debug station; production recipes must drive real hardware."),
                new("enforceWorkspace", "Enforce Workspace", "boolean", false, Group: "Safety",
                    Description: "When enabled, the target must use the robot base frame and robot unit, and X/Y must lie inside the configured rectangle before any command is dispatched."),
                new("workspaceMinX", "Workspace Min X", "number", 0, -1000000000, 1000000000, 1, Unit: "robot unit", Group: "Safety", VisibleWhen: new("enforceWorkspace", ["true"]),
                    Description: "Inclusive lower X bound in the robot base frame/unit. Must be below Workspace Max X."),
                new("workspaceMaxX", "Workspace Max X", "number", 0, -1000000000, 1000000000, 1, Unit: "robot unit", Group: "Safety", VisibleWhen: new("enforceWorkspace", ["true"]),
                    Description: "Inclusive upper X bound in the robot base frame/unit. Must be above Workspace Min X."),
                new("workspaceMinY", "Workspace Min Y", "number", 0, -1000000000, 1000000000, 1, Unit: "robot unit", Group: "Safety", VisibleWhen: new("enforceWorkspace", ["true"]),
                    Description: "Inclusive lower Y bound in the robot base frame/unit. Must be below Workspace Max Y."),
                new("workspaceMaxY", "Workspace Max Y", "number", 0, -1000000000, 1000000000, 1, Unit: "robot unit", Group: "Safety", VisibleWhen: new("enforceWorkspace", ["true"]),
                    Description: "Inclusive upper Y bound in the robot base frame/unit. Must be above Workspace Min Y.")
            ,






                ],
            "Execute a vendor-neutral RobotTarget2D using SendTarget/Move or the standard TargetReady→Execute→Busy→Complete/Error→Ack industrial handshake with timeout/retry policy. accepted means the controller took the command, while completed is only true when the requested motion/cycle finished (SendTarget stops at accepted; Move requires waiting for InPosition; Handshake requires Complete). All actions emit the same traceId/commandOutcome/acknowledged contract. Simulated adapters are rejected before dispatch unless allowSimulatedRobot=true; the action must be declared in the robot capabilities, and enforceWorkspace checks the target against an explicit base-frame rectangle before dispatch. Outputs simulated/driver/workspaceChecked make the actual target explicit.",
            "builtin",
            new VisionToolCapabilities(Deterministic: false, SupportsParallel: false, SupportsRunNode: false),
            Actions: [new(NodeActionKind.RobotCommand, NodeActionCompletion.ProtocolConfirmed)],
            Resources: [new("robot", "robotId")]),
        new(
            "robot.guidance2d",
            "Robot Guidance 2D",
            "Robot",
            [ExecIn, new("pose", VisionDataType.CoordinatePose2D)],
            [new("target", VisionDataType.RobotTarget2D), new("inputPose", VisionDataType.CoordinatePose2D), new("inputX", VisionDataType.Double), new("inputY", VisionDataType.Double), new("inputR", VisionDataType.Double), new("x", VisionDataType.Double), new("y", VisionDataType.Double), new("r", VisionDataType.Double), new("frame", VisionDataType.String), new("unit", VisionDataType.String), new("offsetUnit", VisionDataType.String), new("calibrationAsset", VisionDataType.String), new("calibrationVersion", VisionDataType.String), new("transformAsset", VisionDataType.String), new("calibrationStatus", VisionDataType.String), new("diagnostics", VisionDataType.String), new("warningCount", VisionDataType.Integer), new("attemptCount", VisionDataType.Integer), Next],
            [
                new("robot", "Robot", "text", "ABB", Group: "Target", Description: "Robot identifier the generated target is intended for. When the execution registry is available this free text must resolve to a registered id/name/vendor/model."),
                new("robotId", "Robot ID (registry)", "text", "", Group: "Target", Description: "Optional registered robot id. Takes precedence over the free-text Robot field and writes the canonical id into the target."),
                new("guidanceMode", "Guidance Mode", "select", "EyeToHand", Options: [new("Eye-to-Hand", "EyeToHand"), new("Eye-in-Hand", "EyeInHand"), new("Manual", "Manual")], Group: "Target", Description: "How the input pose is interpreted before offsets are applied."),
                new("expectedFrame", "Expected Frame", "text", "RobotBase", Group: "Target", Description: "Frame the input pose must already be resolved into; mismatch is rejected."),
                new("offsetX", "Pick Offset X", "number", 0, -10000, 10000, 0.001, Unit: "pose unit", Group: "Pick Offset", Description: "X offset added to the pose in the target frame/units."),
                new("offsetY", "Pick Offset Y", "number", 0, -10000, 10000, 0.001, Unit: "pose unit", Group: "Pick Offset", Description: "Y offset added to the pose in the target frame/units."),
                new("angleOffsetDeg", "Angle Offset", "number", 0, -3600, 3600, 0.001, Unit: "deg", Group: "Pick Offset", Description: "Rotation offset added to the pose angle in degrees."),
                new("maxOffsetDistance", "Max Offset Distance (0=off)", "number", 0, 0, 10000, 0.001, Unit: "pose unit", Group: "Limits", Description: "Fail when the pick offset magnitude exceeds this value. 0 disables the gate."),
                new("enforceWorkspace", "Enforce Workspace", "boolean", false, Group: "Limits", Description: "When enabled, the final X/Y must lie inside the configured rectangle. A registered robot also requires the guidance frame/unit to match its base frame/unit."),
                new("workspaceMinX", "Workspace Min X", "number", 0, -1000000000, 1000000000, 1, Unit: "pose unit", Group: "Limits", VisibleWhen: new("enforceWorkspace", ["true"]), Description: "Inclusive lower X bound. Must be below Workspace Max X."),
                new("workspaceMaxX", "Workspace Max X", "number", 0, -1000000000, 1000000000, 1, Unit: "pose unit", Group: "Limits", VisibleWhen: new("enforceWorkspace", ["true"]), Description: "Inclusive upper X bound. Must be above Workspace Min X."),
                new("workspaceMinY", "Workspace Min Y", "number", 0, -1000000000, 1000000000, 1, Unit: "pose unit", Group: "Limits", VisibleWhen: new("enforceWorkspace", ["true"]), Description: "Inclusive lower Y bound. Must be below Workspace Max Y."),
                new("workspaceMaxY", "Workspace Max Y", "number", 0, -1000000000, 1000000000, 1, Unit: "pose unit", Group: "Limits", VisibleWhen: new("enforceWorkspace", ["true"]), Description: "Inclusive upper Y bound. Must be above Workspace Min Y.")
            ,



                new("frame", "Guidance Frame", "text", "", Group: "Target", Description: "Optional output frame label; when set it must exactly match expectedFrame. Empty inherits the validated input pose frame."),
                new("poseSource", "Pose Source", "select", Options: [new("Eye-to-Hand", "EyeToHand"), new("Eye-in-Hand", "EyeInHand"), new("Manual", "Manual"), new("Resolved Robot Frame", "RobotFrame")], Group: "Target", Description: "Source attestation for the input pose; must be chosen explicitly because guidanceMode cannot attest itself. A declared source must match guidanceMode (RobotFrame is accepted only for Manual), otherwise no target is produced."),
                new("offsetUnit", "Pick Offset Unit", "text", "", Group: "Pick Offset", Description: "Unit of offsetX/offsetY. Empty inherits the input pose unit; a non-empty mismatch is rejected instead of mixing units."),
                new("calibrationAsset", "Calibration Asset", "text", "", Group: "Calibration", Description: "Calibration asset id that produced the camera-to-frame mapping behind the input pose. EyeToHand/EyeInHand sources must reference it together with calibrationVersion (or bind transformAsset instead)."),
                new("calibrationVersion", "Calibration Version", "text", "", Group: "Calibration", Description: "Version of the calibration asset. Together with calibrationAsset it forms the traceable evidence for camera-derived poses."),
                new("calibrationValidUntil", "Calibration Valid Until (ISO-8601)", "text", "", Group: "Calibration", Description: "Optional expiry timestamp of the bound calibration. A past or unparsable value is rejected before the target is generated."),
                new("transformAsset", "Transform Asset", "text", "", Group: "Calibration", Description: "Asset id of the frame transform that resolved the pose into expectedFrame (e.g. a frame-tree edge). Accepted as the evidence in place of calibrationAsset+calibrationVersion."),





                ],
            "Create a vendor-neutral RobotTarget2D from a pose already resolved into RobotBase (or another configured robot frame). Validates frame, finite pose/offsets, guidance mode, pick-offset magnitude and the final workspace rectangle. Camera-derived pose sources (EyeToHand/EyeInHand) must bind the calibration/transform asset that put the pose into the expected frame (transformAsset, or calibrationAsset+calibrationVersion with an optional calibrationValidUntil); without that evidence no target is generated. When the execution registry is available the robot is resolved through registered ids/names/vendors/models and the canonical id is written into the target. Pick offset is applied in pose-local coordinates. Emits frame, unit, calibration status and JSON diagnostics. Does not send motion to hardware.",
            "builtin"),
        new(
            "robot.j4TcpCompensation",
            "J4 / TCP Compensation",
            "Robot",
            [ExecIn, new("target", VisionDataType.RobotTarget2D)],
            [new("target", VisionDataType.RobotTarget2D), new("x", VisionDataType.Double), new("y", VisionDataType.Double), new("r", VisionDataType.Double), new("eccentricity", VisionDataType.Double), new("frame", VisionDataType.String), new("unit", VisionDataType.String), new("compensationMode", VisionDataType.String), new("calibrationAsset", VisionDataType.String), new("calibrationVersion", VisionDataType.String), new("calibrationStatus", VisionDataType.String), new("calibrationFingerprint", VisionDataType.String), new("diagnostics", VisionDataType.String), new("warningCount", VisionDataType.Integer), new("attemptCount", VisionDataType.Integer), Next],
            [
                new("tcpOffsetX", "TCP Offset X", "number", 0, -1000, 1000, 0.001, Unit: "target unit", Group: "Eccentricity", Description: "TCP offset X from the J4 rotation centre, in target units."),
                new("tcpOffsetY", "TCP Offset Y", "number", 0, -1000, 1000, 0.001, Unit: "target unit", Group: "Eccentricity", Description: "TCP offset Y from the J4 rotation centre, in target units."),
                new("j4PivotOffsetX", "J4 Pivot Offset X", "number", 0, -1000, 1000, 0.001, Unit: "target unit", Group: "Eccentricity", Description: "J4 pivot offset X in the same frame/units as the target."),
                new("j4PivotOffsetY", "J4 Pivot Offset Y", "number", 0, -1000, 1000, 0.001, Unit: "target unit", Group: "Eccentricity", Description: "J4 pivot offset Y in the same frame/units as the target."),
                new("angleZeroOffsetDeg", "J4 Angle Zero Offset", "number", 0, -360, 360, 0.001, Unit: "deg", Group: "Rotation", Description: "Angle added to the desired TCP rotation before compensation (degrees, normalised to -180..180); subtracted when inverting."),
                new("maxEccentricity", "Max Eccentricity (0=off)", "number", 0, 0, 10000, 0.001, Unit: "target unit", Group: "Eccentricity", Description: "Fail when TCP-to-pivot eccentricity exceeds this value; 0 disables the gate."),
                new("maxTranslation", "Max Compensation Translation (0=off)", "number", 0, 0, 10000, 0.001, Unit: "target unit", Group: "Limits", Description: "Fail when the applied TCP/pivot translation exceeds this magnitude; 0 disables the gate."),
                new("compensationMode", "Compensation Mode", "select", "tcpToPivot", Options: [new("TCP desired → J4 pivot command", "tcpToPivot"), new("J4 pivot desired → TCP command", "pivotToTcp")], Group: "Eccentricity", Description: "tcpToPivot converts a desired TCP pose into the J4 pivot command; pivotToTcp inverts that mapping and recovers the TCP angle by subtracting the zero offset."),
                new("angleUnit", "Angle Unit", "select", "deg", Options: [new("Degrees", "deg"), new("Radians", "rad")], Group: "Rotation", Description: "Unit of target.RDeg / angleZeroOffsetDeg; rad is converted to degrees before compensation."),
                new("offsetFrame", "Offset Frame (empty=target)", "text", "", Group: "Eccentricity", Description: "Frame of all TCP/J4 offsets. Empty explicitly inherits target.Frame; a mismatch rejects compensation."),
                new("offsetUnit", "Offset Unit (empty=target)", "text", "", Group: "Eccentricity", Description: "Length unit of all TCP/J4 offsets. Empty explicitly inherits target.Unit; a mismatch rejects compensation."),
                new("maxAngleDeg", "Max |Angle| deg (0=off)", "number", 0, 0, 360, 0.1, Unit: "deg", Group: "Limits", Description: "Optional magnitude gate on the raw command angle; 0 disables."),
                new("calibrationAsset", "Calibration Asset", "text", "", Group: "Calibration", Description: "Calibration asset id that produced the TCP/pivot/zero offsets. Required when any offset is non-zero."),
                new("calibrationVersion", "Calibration Version", "text", "", Group: "Calibration", Description: "Version of the calibration asset. Required when any offset is non-zero."),
                new("calibrationValidUntil", "Calibration Valid Until (ISO-8601)", "text", "", Group: "Calibration", Description: "Optional expiry timestamp. A past or unparsable value is rejected before compensation."),





                ],
            "Planar compensation for J4 rotation-center/TCP eccentricity: tcpToPivot converts a desired TCP pose into the J4 pivot command pose using (TCP offset - pivot offset) rotated by the commanded angle; pivotToTcp applies the exact inverse and recovers the TCP angle by subtracting the zero offset. Non-zero offsets must reference calibrationAsset/calibrationVersion (optionally calibrationValidUntil) and the applied translation can be bounded with maxTranslation. Validates all finite inputs; emits eccentricity, calibration status/fingerprint and JSON diagnostics. Outputs a target only; it does not send motion to hardware.",
            "builtin"),
    ];
}
