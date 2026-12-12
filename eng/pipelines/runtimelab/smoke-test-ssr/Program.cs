// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SsrSmokeTest.Components;

namespace SsrSmokeTest;

// Server-side rendering of Razor components to HTML with HtmlRenderer, without a web server: parameters, "@foreach",
// a layout, child content, an awaited task in "OnInitializedAsync" and the markup of a streamed first render.
internal static class Program
{
    private static async Task<int> Main()
    {
        using ServiceProvider services = new ServiceCollection().BuildServiceProvider();
        await using HtmlRenderer renderer = new(services, NullLoggerFactory.Instance);

        ParameterView Parameters() => ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["Title"] = "Hello",
            ["Items"] = new List<string> { "alpha", "beta", "gamma <b>" },
        });

        string html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<Page>(Parameters())).ToHtmlString());
        Console.WriteLine(html);

        (string initial, string final) = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.BeginRenderingComponent<Page>(Parameters());
            string initial = root.ToHtmlString();
            await root.QuiescenceTask;
            return (initial, root.ToHtmlString());
        });

        bool ok = html.Contains("<nav>layout nav</nav>")
            && html.Contains("<h2>Hello</h2>")
            && html.Contains("<li>alpha &amp; escaped &lt;5&gt;</li>")
            && html.Contains("<li>gamma &lt;b&gt; &amp; escaped &lt;9&gt;</li>")
            && html.Contains("<p>Delay finished</p>")
            && initial.Contains("<p>Loaded: 0</p>") && !initial.Contains("Delay finished")
            && final == html;

        Console.WriteLine(ok ? "PASSED" : "FAILED");
        return ok ? 100 : 1;
    }
}
