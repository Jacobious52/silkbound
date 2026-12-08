using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace BossRule;

internal sealed record HotfixAsset(int Number, string Name, string Hash, int Size);

internal static class HotfixCatalog {
    internal const string Tag = "v0.3.3602-debug";
    internal const int MaxSize = 4 * 1024 * 1024;
    private static readonly Regex Name = new(@"^hotfix-([0-9]{4})-[a-z0-9-]{1,64}\.module\z");

    internal static HotfixAsset? Select(JObject release, string? requested) {
        if ((string?)release["tag_name"] != Tag || (bool?)release["draft"] != false)
            throw new InvalidDataException("Unexpected release");
        var numbers = new HashSet<int>();
        HotfixAsset? best = null;
        foreach (var asset in release["assets"] as JArray ?? new JArray()) {
            var name = (string?)asset["name"] ?? "";
            var match = Name.Match(name);
            if (!match.Success || (string?)asset["state"] != "uploaded") continue;
            var number = int.Parse(match.Groups[1].Value);
            var digest = (string?)asset["digest"] ?? "";
            var hash = digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest.Substring(7).ToUpperInvariant() : "";
            if (requested != null && hash != requested) continue;
            if (!numbers.Add(number)) throw new InvalidDataException("Duplicate hotfix number");
            if (best != null && best.Number > number) continue;
            int size = (int?)asset["size"] ?? 0;
            if (hash.Length != 64 || !ReloadAgreement.ValidHash(hash) || size is <= 0 or > MaxSize)
                throw new InvalidDataException("Invalid hotfix metadata");
            best = new(number, name, hash, size);
        }
        return best;
    }

}
