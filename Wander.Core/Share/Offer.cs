using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wander.Core.Share
{
    public static class OfferKind
    {
        public const string File = "file";
        public const string Text = "text";
        public const string Link = "link";
    }

    public static class OfferState
    {
        /// <summary>A file whose content has not all arrived at the hub.</summary>
        public const string Uploading = "uploading";
        /// <summary>Complete, waiting for its receiver.</summary>
        public const string Waiting = "waiting";
        public const string Delivered = "delivered";
        public const string Refused = "refused";
        public const string Cancelled = "cancelled";
        public const string Expired = "expired";
        public const string Failed = "failed";

        public static bool IsOpen(string state) => state is Uploading or Waiting;
    }

    /// <summary>One thing on its way from a device to another. Devices are named as the tailnet names them.</summary>
    public record Offer
    {
        public string Id { get; init; } = string.Empty;
        public string Kind { get; init; } = OfferKind.File;
        public string From { get; init; } = string.Empty;
        public string To { get; init; } = string.Empty;
        public string? Name { get; init; }
        public long Size { get; init; }
        public string? Type { get; init; }

        /// <summary>SHA-256 of the content, lower-case hex, worked out by the hub once it has all of it.</summary>
        public string? Sha256 { get; init; }

        /// <summary>The text or the link itself.</summary>
        public string? Data { get; init; }

        public string State { get; init; } = OfferState.Uploading;

        /// <summary>The receiver is set to "ask" and has not said yes.</summary>
        public bool NeedsYes { get; init; }

        public DateTime CreatedAt { get; init; }
        public DateTime ExpiresAt { get; init; }
        public DateTime? EndedAt { get; init; }

        [JsonIgnore]
        public bool IsOpen => OfferState.IsOpen(State);
    }

    /// <summary>What a sender asks for. Who it is from is never part of it: the hub works that out.</summary>
    public record OfferRequest(string? Kind, string? To, string? Name, long? Size, string? Type, string? Data);

    public static class ShareJson
    {
        public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
    }

    /// <summary>A refusal with an HTTP status and a word programs can act on.</summary>
    public class ShareException : Exception
    {
        public int Status { get; }
        public string Code { get; }

        /// <summary>For a piece sent from the wrong place: where the hub is.</summary>
        public long? Offset { get; init; }

        public ShareException(int status, string code, string message) : base(message)
        {
            Status = status;
            Code = code;
        }
    }
}
