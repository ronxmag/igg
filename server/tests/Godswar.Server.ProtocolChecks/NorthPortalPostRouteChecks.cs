using Godswar.Server.Domain.World.Content;
using Godswar.Server.State;

namespace Godswar.Server.ProtocolChecks;

/// <summary>
/// NORTH-PORTAL-POSTS (8 Dec 2026): data step 41 places a props vendor beside the Delphi Forest walk-in on Olympia
/// (map 7). Map 7 already uses both routed props keys, so the post uses Athens_037 "[Props]Vendor" on id 5298. It is a
/// GM row (never published), so it is checked here on its own rather than in the published-endpoint list.
/// </summary>
internal static class NorthPortalPostRouteChecks
{
    public const string CheckName = "NORTH-PORTAL-POSTS Athens_037/5298 props route";

    public static Task RunAsync()
    {
        Check.True(
            CapitalNpcServiceProtocol.TryResolve("Athens_037", 5298u, out var service) &&
            service == CapitalNpcServiceKind.PropsVendor &&
            CapitalNpcServiceProtocol.IsShop(service),
            "Athens_037/5298 sells the props shelf");
        Check.True(
            CapitalNpcServiceProtocol.TryResolve("Athens_021", 5161u, out var athens021) &&
            athens021 == service,
            "Athens_037/5298 sells the same shelf as the Athens_021/5161 props vendor");
        Check.True(
            !CapitalNpcServiceProtocol.TryResolve("Athens_037", 5161u, out _) &&
            !CapitalNpcServiceProtocol.TryResolve("Athens_021", 5298u, out _) &&
            !CapitalNpcServiceProtocol.TryResolve("Athens_037", 5175u, out _),
            "Athens_037 and id 5298 do not route apart or with another key's id");
        Check.True(
            NpcTemplateSeeds.Texts.Any(static seed => seed.NpcKey == "Athens_037") &&
            NpcTemplateSeeds.Appearances.Any(static seed =>
                seed.NpcKey == "Athens_037" && seed.TemplateKey == "Athens_037_Male14"),
            "Athens_037 and its Athens_037_Male14 template are in the client NPC.INI seed, so a GM row can place it");
        return Task.CompletedTask;
    }
}
