using System;
using System.Collections.Generic;
using System.IO;

namespace Wander.Core.Share
{
    /// <summary>
    /// Settings of Share (docs/PLAN-20261231-SHARE.md): section "Wander:Share" of appsettings.json, then of
    /// ~/.wander/settings.json, where a machine keeps what is its own.
    /// </summary>
    public class ShareOptions
    {
        public const string SectionName = "Wander:Share";

        /// <summary>This machine takes the offers and keeps what is waiting. One machine per tailnet.</summary>
        public bool Hub { get; set; }

        /// <summary>This machine picks up what is sent to it.</summary>
        public bool Receive { get; set; }

        /// <summary>Where the hub is, e.g. "http://main-pc:8802". Empty on the hub itself.</summary>
        public string HubUrl { get; set; } = string.Empty;

        public int Port { get; set; } = 8802;

        /// <summary>Where the hub keeps what is waiting. No default: it can hold many GB, so the drive is a choice.</summary>
        public string Store { get; set; } = string.Empty;

        /// <summary>Where this machine puts what it receives.</summary>
        public string Inbox { get; set; } =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Wander");

        public long MaxFileBytes { get; set; } = 10L << 30;

        /// <summary>Everything waiting together, counted at its full size from the moment it is offered.</summary>
        public long MaxWaitingBytes { get; set; } = 50L << 30;

        /// <summary>The store's drive always keeps this much free.</summary>
        public long MinFreeBytes { get; set; } = 20L << 30;

        public int MaxTextBytes { get; set; } = 256 * 1024;

        public int KeepDays { get; set; } = 7;

        /// <summary>Tagged devices (servers) receive, but only those named here may send.</summary>
        public string[] ServersMaySend { get; set; } = Array.Empty<string>();

        /// <summary>What a receiving device does with an offer, by its name: automatic (when not named), ask or never.</summary>
        public Dictionary<string, string> Devices { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Other names the hub is reached by, such as the web page's behind an https front door.</summary>
        public string[] Names { get; set; } = Array.Empty<string>();

        public string ResolvedHubUrl => string.IsNullOrWhiteSpace(HubUrl) ? $"http://127.0.0.1:{Port}" : HubUrl.TrimEnd('/');
    }
}
