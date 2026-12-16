// SPDX-License-Identifier: MIT
// The protocol error codes and the error type both halves report.
//
// The codes are the closed set in `docs/protocol.md`. Every error carries a
// code from that set and a short detail naming the record, message or field
// that failed, so a log line is enough to find the bug.

using System;

namespace UKMC.Protocol
{
    /// <summary>One of the error codes defined by protocol version 1.</summary>
    public enum ErrorCode
    {
        AuthFailed,
        UnsupportedVersion,
        TransportUnavailable,
        MappingMismatch,
        HandshakeFailed,
        Busy,
        UnknownMessage,
        BadMessage,
        MessageTooLarge,
        BadRecord,
        FrameInvalid,
        DisplayFailed,
        Timeout,
        ProtocolError,
        InternalError,
        ShuttingDown,
    }

    /// <summary>Wire names of the error codes, for logs and `error` messages.</summary>
    public static class ErrorCodeWire
    {
        /// <summary>All codes, in the order of the table in `docs/protocol.md`.</summary>
        public static readonly ErrorCode[] All =
        {
            ErrorCode.AuthFailed,
            ErrorCode.UnsupportedVersion,
            ErrorCode.TransportUnavailable,
            ErrorCode.MappingMismatch,
            ErrorCode.HandshakeFailed,
            ErrorCode.Busy,
            ErrorCode.UnknownMessage,
            ErrorCode.BadMessage,
            ErrorCode.MessageTooLarge,
            ErrorCode.BadRecord,
            ErrorCode.FrameInvalid,
            ErrorCode.DisplayFailed,
            ErrorCode.Timeout,
            ErrorCode.ProtocolError,
            ErrorCode.InternalError,
            ErrorCode.ShuttingDown,
        };

        /// <summary>The wire name of this code.</summary>
        public static string ToWireName(this ErrorCode code)
        {
            switch (code)
            {
                case ErrorCode.AuthFailed: return "auth_failed";
                case ErrorCode.UnsupportedVersion: return "unsupported_version";
                case ErrorCode.TransportUnavailable: return "transport_unavailable";
                case ErrorCode.MappingMismatch: return "mapping_mismatch";
                case ErrorCode.HandshakeFailed: return "handshake_failed";
                case ErrorCode.Busy: return "busy";
                case ErrorCode.UnknownMessage: return "unknown_message";
                case ErrorCode.BadMessage: return "bad_message";
                case ErrorCode.MessageTooLarge: return "message_too_large";
                case ErrorCode.BadRecord: return "bad_record";
                case ErrorCode.FrameInvalid: return "frame_invalid";
                case ErrorCode.DisplayFailed: return "display_failed";
                case ErrorCode.Timeout: return "timeout";
                case ErrorCode.ProtocolError: return "protocol_error";
                case ErrorCode.InternalError: return "internal_error";
                case ErrorCode.ShuttingDown: return "shutting_down";
                default:
                    throw new ArgumentOutOfRangeException(nameof(code), code, "unknown error code");
            }
        }

        /// <summary>Parse a wire name. Unknown names are <c>null</c>.</summary>
        public static ErrorCode? ParseWire(string name)
        {
            switch (name)
            {
                case "auth_failed": return ErrorCode.AuthFailed;
                case "unsupported_version": return ErrorCode.UnsupportedVersion;
                case "transport_unavailable": return ErrorCode.TransportUnavailable;
                case "mapping_mismatch": return ErrorCode.MappingMismatch;
                case "handshake_failed": return ErrorCode.HandshakeFailed;
                case "busy": return ErrorCode.Busy;
                case "unknown_message": return ErrorCode.UnknownMessage;
                case "bad_message": return ErrorCode.BadMessage;
                case "message_too_large": return ErrorCode.MessageTooLarge;
                case "bad_record": return ErrorCode.BadRecord;
                case "frame_invalid": return ErrorCode.FrameInvalid;
                case "display_failed": return ErrorCode.DisplayFailed;
                case "timeout": return ErrorCode.Timeout;
                case "protocol_error": return ErrorCode.ProtocolError;
                case "internal_error": return ErrorCode.InternalError;
                case "shutting_down": return ErrorCode.ShuttingDown;
                default: return null;
            }
        }
    }

    /// <summary>A protocol failure with its wire code and a human-readable detail.</summary>
    public class ProtocolException : Exception
    {
        public ErrorCode Code { get; }

        public string Detail { get; }

        public ProtocolException(ErrorCode code, string detail)
            : base(code.ToWireName() + ": " + detail)
        {
            Code = code;
            Detail = detail;
        }

        public static ProtocolException BadMessage(string detail)
        {
            return new ProtocolException(ErrorCode.BadMessage, detail);
        }

        public static ProtocolException MessageTooLarge(string detail)
        {
            return new ProtocolException(ErrorCode.MessageTooLarge, detail);
        }

        public static ProtocolException BadRecord(string detail)
        {
            return new ProtocolException(ErrorCode.BadRecord, detail);
        }

        public static ProtocolException UnknownMessage(string detail)
        {
            return new ProtocolException(ErrorCode.UnknownMessage, detail);
        }

        public static ProtocolException FrameInvalid(string detail)
        {
            return new ProtocolException(ErrorCode.FrameInvalid, detail);
        }

        public static ProtocolException UnsupportedVersion(string detail)
        {
            return new ProtocolException(ErrorCode.UnsupportedVersion, detail);
        }
    }
}
