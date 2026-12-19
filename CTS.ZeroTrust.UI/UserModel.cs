// ==============================================================================
// CTS ZERO TRUST ENGINE - IAM LEDGER OPERATOR MODEL
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// ==============================================================================

using System;
using System.Text.Json.Serialization;

namespace CTS.ZeroTrust.UI;

public sealed class UserModel
{
    [JsonPropertyName("user_id")]
    public string UserId { get; set; } = string.Empty;

    [JsonPropertyName("username")]
    public string Username { get; set; } = string.Empty;

    [JsonPropertyName("full_name")]
    public string? FullName { get; set; }

    [JsonPropertyName("email_address")]
    public string? EmailAddress { get; set; }

    [JsonPropertyName("role")]
    public string Role { get; set; } = "User";

    [JsonPropertyName("is_active")]
    public bool IsActive { get; set; }

    [JsonPropertyName("vpn_ip_address")]
    public string? VpnIpAddress { get; set; }

    [JsonPropertyName("last_login")]
    public string? LastLogin { get; set; }

    [JsonPropertyName("profile_photo_path")]
    public string? ProfilePhotoPath { get; set; }

    [JsonPropertyName("scrape_locked_until")]
    public string? ScrapeLockedUntil { get; set; }

    [JsonPropertyName("scrape_lock_reason")]
    public string? ScrapeLockReason { get; set; }

    [JsonIgnore]
    public bool IsQuarantined => !string.IsNullOrWhiteSpace(ScrapeLockReason);

    [JsonIgnore]
    public string UIDisplayName => string.IsNullOrWhiteSpace(FullName) ? Username : FullName;

    [JsonIgnore]
    public string UIStatusText => !IsActive ? "SUSPENDED" : (IsQuarantined ? "QUARANTINED" : "ACTIVE");

    [JsonIgnore]
    public string UIStatusColor => !IsActive ? "#ef4444" : (IsQuarantined ? "#f59e0b" : "#10b981");
}