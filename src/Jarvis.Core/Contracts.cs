namespace Jarvis.Core;

// Versioned Named Pipe envelope: protocolVersion|requestId|messageType|payload
// Policy: every tool call checked; approval tied to exact action+args+target (Milestone 4).
public sealed record PipeEnvelope(int ProtocolVersion, string RequestId, string MessageType, string Payload);
// IAIProvider implemented in Jarvis.App/Brain.cs (Gemini main, Ollama backup) — Milestone 2
public enum PermissionLevel { ReadOnly = 0, Reversible = 1, Sensitive = 2, HighRisk = 3 }
