using p3ppc.extendedBuffs.Configuration;
using p3ppc.extendedBuffs.Template;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.Enums;
using Reloaded.Hooks.Definitions.X64;

namespace p3ppc.extendedBuffs;

public sealed unsafe class Mod : ModBase
{
    // Unit battle data: a signed 4-bit level and a 4-bit turn counter per stat, five stats with durations
    private const int Flags = 0x14;
    private const int Levels = 0x1C;
    private const int Timers = 0x29;
    private const int TimedStats = 5;
    private const uint LongDuration = 0x200000;

    // Skill effect masks: bit 2n raises stat n, bit 2n+1 lowers it
    private const uint Raises = 0x155;
    private const uint Lowers = 0x2AA;
    private const int SkillSize = 0x28;
    private const int SkillEffects = 0x20;

    private Config _config;
    private IHook<ChangeStatDelegate>? _changeStat;
    private IHook<SetTimerDelegate>? _setTimer;
    private IHook<AllAffectedDelegate>? _allAffected;
    private IAsmHook? _targetAffected;
    private IReverseWrapper<TargetAffectedDelegate>? _targetAffectedWrapper;
    private nint _enemyTable;
    private nint _skillTable;

    // Turns a buff or debuff has left beyond what its timer can hold
    private readonly Dictionary<(nint Unit, int Stat), int> _banked = new();

    public Mod(ModContext context)
    {
        _config = context.Configuration;
        if (!Utils.Initialise(context.Logger, context.Configuration, context.ModLoader))
        {
            return;
        }
        if (context.Hooks == null)
        {
            Utils.LogError("Reloaded.Hooks is unavailable.");
            return;
        }
        var hooks = context.Hooks;

        Utils.SigScan("48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 48 83 EC 20 48 8B E9 41 0F B6 D8 48 8D 0D ?? ?? ?? ?? 0F B6 F2", "ChangeStat", address =>
        {
            _changeStat = hooks.CreateHook<ChangeStatDelegate>(ChangeStat, address).Activate();
        });

        Utils.SigScan("48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 20 48 8B F1 41 0F B6 D8 48 8D 0D ?? ?? ?? ?? 0F B6 FA E8 ?? ?? ?? ?? 40 80 FF 16 72 15 8B 15 ?? ?? ?? ?? 48 8D 0D ?? ?? ?? ?? 83 C2 03 E8 ?? ?? ?? ?? 84 DB 79 15", "SetStatTimer", address =>
        {
            _setTimer = hooks.CreateHook<SetTimerDelegate>(SetTimer, address).Activate();
        });

        Utils.SigScan("48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 48 89 7C 24 20 41 54 41 56 41 57 48 83 EC 20 48 8B F9 45 8B E0", "AllTargetsAffected", address =>
        {
            _allAffected = hooks.CreateHook<AllAffectedDelegate>(AllAffected, address).Activate();
        });

        // Skill execution checks each target again in protected code, behind a stub that can't be hooked
        // (junk bytes follow its jump). Its result is filtered before the game saves it at [rsp+0x92]; the
        // game reads that saved copy again later to show "Already in effect", so it must change there too
        Utils.SigScan("48 8B CF 8B 94 24 98 00 00 00 E8 ?? ?? ?? ?? 66 89 84 24 92 00 00 00", "TargetAffected", address =>
        {
            string[] asm =
            {
                "use64",
                "mov ecx, eax",
                "mov edx, [rsp + 0x98]",
                hooks.Utilities.GetAbsoluteCallMnemonics<TargetAffectedDelegate>(TargetAffected, out _targetAffectedWrapper),
            };
            _targetAffected = hooks.CreateAsmHook(asm, address + 15, AsmHookBehaviour.ExecuteFirst).Activate();
        });

        Utils.SigScan("48 8B 0D ?? ?? ?? ?? 89 84 24 94 00 00 00 48 8B 84 24 A0 00 00 00 80 7C C1 18 01", "SkillTable", address =>
        {
            _skillTable = (nint)Utils.GetGlobalAddress((nuint)(address + 3));
        });

        Utils.SigScan("48 8B 05 ?? ?? ?? ?? 45 0F B6 F6 66 85 14 01 B8 06 00 00 00", "EnemyTable", address =>
        {
            _enemyTable = (nint)Utils.GetGlobalAddress((nuint)(address + 3));
        });
    }

    private int ChangeStat(nint unit, byte stat, sbyte change)
    {
        if (stat >= TimedStats || change == 0)
        {
            return _changeStat!.OriginalFunction(unit, stat, change);
        }

        int level = Level(unit, stat);
        int timer = Timer(unit, stat);
        _banked.TryGetValue((unit, stat), out int banked);
        int result = _changeStat!.OriginalFunction(unit, stat, change);

        // Casting a Kaja or Kunda that's already in effect. The game has just put the timer back to the start,
        // so the turns left plus the extra ones go in the bank, minus what the fresh timer already covers
        if (level != 0 && Math.Sign(level) == Math.Sign(change))
        {
            int limit = Limit(unit);
            int left = limit - timer + banked;
            int extended = Math.Max(limit, Math.Min(left + _config.TurnsAdded, _config.MaxTurns));
            _banked[(unit, stat)] = extended - limit;
            Utils.LogDebug($"Stat {stat} recast with {left} turns left, now {extended}.");
        }
        else
        {
            _banked.Remove((unit, stat));
        }
        return result;
    }

    private nint SetTimer(nint unit, byte stat, byte value)
    {
        // The game ticks each active timer up by one a turn. A banked turn is spent instead of the tick
        if (value > 0 && stat < TimedStats && _banked.TryGetValue((unit, stat), out int banked) && banked > 0)
        {
            _banked[(unit, stat)] = banked - 1;
            value--;
        }
        return _setTimer!.OriginalFunction(unit, stat, value);
    }

    // The game won't cast a skill when every target already has its effect, which stops recasting.
    // Heat Riser style skills that carry other effects too are left alone
    private int AllAffected(nint action, nint unused, uint effects)
    {
        int result = _allAffected!.OriginalFunction(action, unused, effects);
        if (result != 0 && OnlyStats(effects))
        {
            Utils.LogDebug($"Allowed recast on targets, effects 0x{effects:X}.");
            return 0;
        }
        return result;
    }

    private int TargetAffected(int result, int skill)
    {
        if (result == 0 || skill <= 0 || _skillTable == 0)
        {
            return result;
        }
        nint table = *(nint*)_skillTable;
        uint effects = table != 0 ? *(uint*)(table + skill * SkillSize + SkillEffects) : 0;
        if (OnlyStats(effects))
        {
            Utils.LogDebug($"Allowed recast on target, skill {skill}.");
            return 0;
        }
        Utils.LogDebug($"Target check blocked skill {skill} (result {result}, effects 0x{effects:X}).");
        return result;
    }

    private static bool OnlyStats(uint effects) => effects != 0 && ((effects & ~Raises) == 0 || (effects & ~Lowers) == 0);

    private static int Level(nint unit, int stat)
    {
        int nibble = (*(byte*)(unit + Levels + stat / 2) >> (stat % 2 * 4)) & 0xF;
        return nibble < 8 ? nibble : nibble - 15;
    }

    private static int Timer(nint unit, int stat) => (*(byte*)(unit + Timers + stat / 2) >> (stat % 2 * 4)) & 0xF;

    // Same rule as the game's expiry check: 3 turns, 6 for enemies flagged as bosses, doubled by Heat Riser's flag
    private int Limit(nint unit)
    {
        int limit = 3;
        ushort id = *(ushort*)(unit + 2);
        if ((*(byte*)unit & 4) != 0 && id < 0x150 && _enemyTable != 0)
        {
            nint table = *(nint*)_enemyTable;
            if (table != 0 && (*(ushort*)(table + id * 0x3E) & 0x1000) != 0)
            {
                limit = 6;
            }
        }
        if ((*(uint*)(unit + Flags) & LongDuration) != 0)
        {
            limit *= 2;
        }
        return limit;
    }

    public override void ConfigurationUpdated(Config configuration)
    {
        _config = configuration;
        Utils.UpdateConfiguration(configuration);
    }

    [Function(CallingConventions.Microsoft)] private delegate int ChangeStatDelegate(nint unit, byte stat, sbyte change);
    [Function(CallingConventions.Microsoft)] private delegate nint SetTimerDelegate(nint unit, byte stat, byte value);
    [Function(CallingConventions.Microsoft)] private delegate int AllAffectedDelegate(nint action, nint unused, uint effects);
    [Function(CallingConventions.Microsoft)] private delegate int TargetAffectedDelegate(int result, int skill);

#pragma warning disable CS8618
    public Mod() { }
#pragma warning restore CS8618
}
