using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace VSGlobe;

public class ServerCommands : ModSystem
{
    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    public override void StartServerSide(ICoreServerAPI api)
    {
        api.ChatCommands.Create("globe")
            .WithDescription("Compare the copied land with the real land")
            .RequiresPrivilege(Privilege.controlserver)
            .HandleWith(_ => TextCommandResult.Success(MirrorSystem.Instance?.Check() ?? "This world is not a globe"))
            .BeginSubCommand("timezones")
                .WithDescription("Whether it is night on one side of the globe while it is day on the other")
                .WithArgs(api.ChatCommands.Parsers.Bool("on"))
                .HandleWith(args => SetTimeZones(api, (bool)args[0]))
            .EndSubCommand()
            .BeginSubCommand("discovered")
                .WithDescription("Whether the map shows the whole planet, or only where you have been")
                .WithArgs(api.ChatCommands.Parsers.Bool("on"))
                .HandleWith(args => DiscoveredMap.Switch(api, (bool)args[0]))
            .EndSubCommand();
    }

    static TextCommandResult SetTimeZones(ICoreServerAPI api, bool on)
    {
        if (!Globe.HasClimate) return TextCommandResult.Success("This only works in globes made with version 0.1.7 or newer.");
        api.WorldManager.SaveGame.WorldConfiguration.SetBool(TimeZones.ConfigKey, on);
        return TextCommandResult.Success($"Time zones will be {(on ? "on" : "off")} the next time this world is started.");
    }
}
