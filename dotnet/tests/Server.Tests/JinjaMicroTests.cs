using System.Text.Json;
using Server.Templates.Jinja;
using Xunit;

namespace Server.Tests;

public class JinjaMicroTests
{
    private static string R(string src, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var ctx = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in doc.RootElement.EnumerateObject())
            ctx[p.Name] = JinJson.FromJson(p.Value);
        return new JinTemplate(src).Render(ctx);
    }

    [Fact]
    public void Int_Stays_Int()
    {
        Assert.Equal("3", R("{{ v }}", "{\"v\":3}"));
        Assert.Equal("3", R("{{ v | tojson }}", "{\"v\":3}"));
        Assert.Equal("3", R("{{ v | string }}", "{\"v\":3}"));
        Assert.Equal("3", R("{{ v | string if v is string else v | tojson | safe }}", "{\"v\":3}"));
        Assert.Equal("3", R("{{ d.a }}", "{\"d\":{\"a\":3}}"));
        Assert.Equal("3", R("{% for k, x in d|items %}{{ x }}{% endfor %}", "{\"d\":{\"a\":3}}"));
    }
}
