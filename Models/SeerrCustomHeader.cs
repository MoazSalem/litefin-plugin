// <copyright file="SeerrCustomHeader.cs" company="Jellyfin Project">
// Copyright (c) Jellyfin Project. All rights reserved.
// </copyright>

namespace Litefin.Plugin.Models;

/// <summary>
/// Represents a custom HTTP header definition for outgoing Seerr requests.
/// Used to authenticate against Cloudflare Access, Pangolin, or other reverse proxies.
/// </summary>
public class SeerrCustomHeader
{
    /// <summary>
    /// Gets or sets the HTTP header name (e.g. CF-Access-Client-Id).
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the HTTP header value.
    /// </summary>
    public string Value { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether this header is active.
    /// </summary>
    public bool Enabled { get; set; } = true;
}
