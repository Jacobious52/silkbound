using System.IO;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BossRule.Tests;

public class HotfixCatalogTests {
    private static readonly string Hash = new('A', 64), Earlier = new('B', 64);
    private static JObject Asset(string name, string hash) => new() {
        ["name"] = name, ["state"] = "uploaded", ["digest"] = "sha256:" + hash, ["size"] = 123
    };
    private static JObject Release(params JObject[] assets) => new() {
        ["tag_name"] = HotfixCatalog.Tag, ["draft"] = false, ["assets"] = new JArray(assets)
    };

    [Fact]
    public void Selects_latest_or_exact_group_revision() {
        var release = Release(Asset("hotfix-0002-doors.module", Hash), Asset("hotfix-0001-example.module", Earlier),
            Asset("../hotfix-9999-bad.module", Hash));
        Assert.Equal(2, HotfixCatalog.Select(release, null)!.Number);
        Assert.Equal(1, HotfixCatalog.Select(release, Earlier)!.Number);
        Assert.Null(HotfixCatalog.Select(release, new string('F',64)));
    }

    [Fact]
    public void Rejects_wrong_release_missing_digest_oversize_and_duplicate_numbers() {
        var a = Asset("hotfix-0002-doors.module", Hash);
        var wrong = Release(a);
        wrong["tag_name"] = "other";
        Assert.Throws<InvalidDataException>(() => HotfixCatalog.Select(wrong, null));
        Assert.Throws<InvalidDataException>(() => HotfixCatalog.Select(Release(a, a), null));
        a["size"] = HotfixCatalog.MaxSize + 1;
        Assert.Throws<InvalidDataException>(() => HotfixCatalog.Select(Release(a), null));
        a["size"] = 64;
        a.Remove("digest");
        Assert.Throws<InvalidDataException>(() => HotfixCatalog.Select(Release(a), null));
    }
}
