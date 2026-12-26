// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Enums;

namespace LinuxMadeSane.Core.Models.Caddy;

public static class CaddyHybridTls
{
    public static string Directive(HybridKeyExchangePolicy policy, bool internalIssuer = false)
    {
        var tls = internalIssuer ? "tls internal" : "tls";
        return policy switch
        {
            HybridKeyExchangePolicy.SystemDefault => internalIssuer ? "    tls internal\n" : "",
            HybridKeyExchangePolicy.PreferHybrid => $"    {tls} {{\n        curves x25519mlkem768 x25519 secp256r1 secp384r1\n    }}\n",
            HybridKeyExchangePolicy.RequireHybrid => $"    {tls} {{\n        protocols tls1.3\n        curves x25519mlkem768\n    }}\n",
            _ => throw new ArgumentOutOfRangeException(nameof(policy))
        };
    }
}
