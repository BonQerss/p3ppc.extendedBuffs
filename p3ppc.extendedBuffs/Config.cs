using System.ComponentModel;
using p3ppc.extendedBuffs.Template.Configuration;

namespace p3ppc.extendedBuffs.Configuration;

public sealed class Config : Configurable<Config>
{
    [DisplayName("Turns Added on Recast")]
    [Description("Casting a Kaja or Kunda that's still in effect adds this many turns to what's left, instead of just resetting it.")]
    [DefaultValue(3)]
    public int TurnsAdded { get; set; } = 3;

    [DisplayName("Most Turns")]
    [Description("A buff or debuff never lasts longer than this many turns. It never drops below the game's own length either.")]
    [DefaultValue(15)]
    public int MaxTurns { get; set; } = 15;

    [DisplayName("Debug Logging")]
    [Description("Logs each recast and its new length to the Reloaded console.")]
    [DefaultValue(false)]
    public bool DebugEnabled { get; set; } = false;
}

public sealed class ConfiguratorMixin : ConfiguratorMixinBase
{
}
