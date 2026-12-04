using Gua.Core;
using Gua.Testing;
using Xunit;

namespace Gua.UiTests;

public sealed class MenuTests
{
    [Fact]
    public void PlayButtonOpensLoadingScreen()
    {
        using var ui = new GuaContext();
        var host = new GuaTestHost(ui);
        bool loading = false;
        void TitleFrame() => host.Frame("title", frame =>
        {
            if (frame.Button("play", "Play", new GuaBounds(0, 0, 120, 40)))
                loading = true;
        });

        TitleFrame();
        GuaAssertions.GetByRole(ui, "button", "Play").Click();
        TitleFrame();
        host.Frame("loading", frame =>
        {
            if (loading) frame.Text("status", "Loading...", new GuaBounds(0, 48, 200, 24));
        });
        GuaAssertions.GetByRole(ui, "text", "Loading...").ToBeVisible();
    }
}
