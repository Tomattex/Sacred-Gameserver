using System.Buffers.Binary;

namespace SacredGameserver.Game;

/// <summary>
/// Whether an item can exist (CheckItem, 0x40F840): its record is compared with its type's template, brought to the
/// item's level. The upgrades set into it count as items of their own and their points are taken off first. The
/// original works in x87 doubles and stores floats; the casts here are its stores, so that the results agree.
/// Offsets are the record's: type +0, flags +4 (quality in bits 24..27, rarity in 16..19), price +8, upgrade slots
/// +0xC, level needed +0x14, level +0x19, damage +0x1C and up to +0x24, attack +0x2C, defence +0x2E, resistances
/// +0x32, eight bonuses: attribute +0x3A, code +0x4A, value +0x6A.
/// </summary>
public sealed class ItemCheck(ItemData data, Random? random = null)
{
    private const int Type = 0;
    private const int Flags = 4;
    private const int Price = 8;
    private const int Slots = 0xC;
    private const int Needed = 0x14;
    private const int Level = 0x19;
    private const int Attack = 0x2C;
    private const int Defence = 0x2E;
    private const int Attributes = 0x3A;
    private const int Codes = 0x4A;
    private const int Values = 0x6A;
    private const int NeededBefore = 0x7A;
    private const int UpgradePercent = 0x81;
    private const int Compared = 0x81;

    private const uint Rarity = 0xF0000;
    private const uint Unique = 0xF0000;
    private const uint HeroClasses = 0xC0003F;
    private const uint LevelKnown = 0x80000000;

    private const int Potion = 9;
    private const int Upgrade = 28;
    private const int Bolt = 26;
    private const int NoCheck = 3809;

    // What the original allows an item over its template.
    private const float Tolerance = 1.1f;
    private const float StrictTolerance = 1.05f;
    private const float Epsilon = 1.1920928955078125e-07f;

    private static readonly int[] Highest = [0x24, 0x26, 0x28, 0x2A];
    private static readonly int[] Lowest = [0x1C, 0x1E, 0x20, 0x22];
    private static readonly int[] Resistances = [0x32, 0x34, 0x36, 0x38];
    private static readonly int[] Scaled = [.. Highest, .. Lowest, .. Resistances, Attack, Defence];

    /// <summary>
    /// Whether the item was changed, or would have to be, and how much of it cannot be: a cheated item is one that
    /// is changed and counts any.
    /// </summary>
    public readonly record struct Result(bool Changed, int Impossible)
    {
        public bool Cheated => Changed && Impossible != 0;
    }

    /// <summary>
    /// Checks an item. Some corrections are made in any case, as in the original; <paramref name="repair"/> makes
    /// them all.
    /// </summary>
    /// <param name="item">The item's own record.</param>
    /// <param name="upgrades">The records of its upgrades.</param>
    /// <param name="repair">Whether to put right what is wrong.</param>
    public Result Check(Span<byte> item, Span<byte> upgrades, bool repair)
    {
        if (data.ClassOf(I32(item, Type)) == Potion)
        {
            return default;
        }
        OrderDamage(item);
        return CheckRecord(item, upgrades, repair);
    }

    private Result CheckRecord(Span<byte> r, Span<byte> upgrades, bool repair)
    {
        var type = I32(r, Type);
        if (type == NoCheck)
        {
            return default;
        }
        if (!data.IsKnown(type))
        {
            if (repair)
            {
                r.Clear();
            }
            return new Result(true, 1);
        }
        var basic = data.BaseOf(type);
        var kind = data.ClassOf(basic);
        var impossible = 0;
        ItemData.Generation? generation = null;
        if (kind == Bolt)
        {
            var bolt = data.TemplateOf(type).Record;
            var same = r[..4].SequenceEqual(bolt.AsSpan(0, 4)) && r[(Price + 4)..Compared].SequenceEqual(bolt.AsSpan((Price + 4)..Compared));
            return new Result(false, same ? 0 : 1);
        }
        if (kind != Upgrade)
        {
            generation = data.GenerationOf(basic);
            if (generation is null)
            {
                var only = data.TemplateOf(basic).Record;
                // Always the same item. The template's price isn't worked out here, so it isn't compared.
                if (r[..Price].SequenceEqual(only.AsSpan(0, Price)) && r[(Price + 4)..Compared].SequenceEqual(only.AsSpan((Price + 4)..Compared)))
                {
                    return default;
                }
                if (repair)
                {
                    only.AsSpan(0, Price).CopyTo(r);
                    only.AsSpan((Price + 4)..Compared).CopyTo(r[(Price + 4)..]);
                }
                return new Result(true, 0);
            }
        }

        var changed = false;
        Span<byte> own = stackalloc byte[ItemData.RecordSize];
        r.CopyTo(own);
        var highest = Sum(r, Highest);
        var lowest = Sum(r, Lowest);
        var resistance = Sum(r, Resistances);
        var upgradeLevel = 1;
        for (var i = 0; i < upgrades.Length / ItemData.RecordSize; i++)
        {
            var u = upgrades.Slice(i * ItemData.RecordSize, ItemData.RecordSize);
            OrderDamage(u);
            var upgrade = I32(u, Type);
            if (!(data.ClassOf(upgrade) is 8 or 20 or Bolt or Upgrade) && upgrade is not (5100 or 6075 or 6076 or 6089 or 6112 or 6113))
            {
                if (repair)
                {
                    u.Clear();
                }
                changed = true;
                impossible++;
                continue;
            }
            (changed, var wrong) = CheckRecord(u, [], repair: true);
            impossible += wrong;
            var slot = i < 8 ? r[Slots + i] switch { 1 => 1f, 2 => 3f, 3 or 4 => 9f, _ => 0f } : 0f;
            var factor = (float)((double)(float)((double)u[UpgradePercent] + slot) / 100 + 1);
            foreach (var at in Highest)
            {
                TakeOff(ref highest, own, at, Int((double)I16(u, at) * factor));
            }
            foreach (var at in Lowest)
            {
                TakeOff(ref lowest, own, at, Int((double)I16(u, at) * factor));
            }
            foreach (var at in Resistances)
            {
                TakeOff(ref resistance, own, at, Int((double)I16(u, at) * factor));
            }
            uint unused = 0;
            TakeOff(ref unused, own, Attack, Int((double)I16(u, Attack) * factor));
            TakeOff(ref unused, own, Defence, Int((double)I16(u, Defence) * factor));
            upgradeLevel = Math.Max(upgradeLevel, u[Level]);
        }

        // Its strength in percent of what the type has at level 0.
        var damage = lowest != 0 ? (float)((double)(float)(lowest + highest) / 2) : highest;
        var strength = Math.Max(1f, (float)((double)(float)resistance + damage));
        if (generation is not null)
        {
            strength = (float)((double)strength * 100 / generation.Points);
        }

        var unique = (U32(r, Flags) & Rarity) == Unique;
        Span<byte> made = stackalloc byte[ItemData.RecordSize];
        if (!unique)
        {
            data.TemplateOf(type).Record.CopyTo(made);
            if (own[Level] > made[Level])
            {
                Scale(made, own[Level], QualityOf(U32(own, Flags)));
            }
            if (WithinTemplate(own, made))
            {
                return default;
            }
            changed |= Limit(r, Attack, I16(own, Attack), generation?.AttackShare ?? 0, strength, repair);
            changed |= Limit(r, Defence, I16(own, Defence), generation?.DefenceShare ?? 0, strength, repair);
        }

        strength = (float)((double)strength - data.StrengthAtStart);
        strength = strength > 1 ? strength : 1;
        var most = (float)(((double)data.StrengthAtHundred - data.StrengthAtStart) / 100 * (255.0 / data.RequiredShare + 0.5));
        if ((double)most * StrictTolerance < strength && r[Level] < 0xFF)
        {
            r[Level] = 0xFF;
            r[Needed] = 0xFF;
            impossible++;
        }
        var upgradesDecide = upgradeLevel > r[Level] && r[Needed] == r[NeededBefore] && impossible == 0;

        if (!unique)
        {
            changed |= CheckBonuses(r, repair);
        }
        var origin = unique ? type : data.BaseOf(type);
        var template = data.TemplateOf(origin);
        if (impossible == 0 && (unique || template.OwnBonuses) &&
            (U32(template.Record, Flags) & Rarity) == Unique)
        {
            template.Record.CopyTo(made);
            changed = CompareUnique(r, own, made, template.Record, generation, upgrades.Length > 0, repair);
            impossible = 0;
        }
        if (upgradesDecide)
        {
            r[Level] = (byte)upgradeLevel;
            r[Needed] = (byte)Int((double)upgradeLevel * data.RequiredShare);
        }
        return new Result(changed, impossible);
    }

    /// <summary>Whether an item has nothing its template, at the item's level, doesn't have (0x4104A2..0x410AD9).</summary>
    private static bool WithinTemplate(ReadOnlySpan<byte> own, ReadOnlySpan<byte> made)
    {
        for (var i = 0; i < 8; i++)
        {
            if (made[Slots + i] < own[Slots + i])
            {
                return false;
            }
        }
        for (var i = 0; i < 5; i++)
        {
            if ((made[Needed + i] - 1) / (double)Tolerance > own[Needed])
            {
                return false;
            }
        }
        if (made[0x1A] != own[0x1A] || made[0x1B] / (double)Tolerance > own[0x1B])
        {
            return false;
        }
        foreach (var at in Scaled)
        {
            if ((I16(made, at) + 1) * (double)Tolerance < I16(own, at))
            {
                return false;
            }
        }
        for (var i = 0; i < 8; i++)
        {
            int limit = I16(made, Values + 2 * i);
            var value = I16(own, Values + 2 * i);
            if (I16(made, Attributes + 2 * i) != I16(own, Attributes + 2 * i) || U32(made, Codes + 4 * i) != U32(own, Codes + 4 * i) ||
                (limit >= 0 ? (limit + 1) * (double)Tolerance : (limit + 1) / (double)Tolerance) < value)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Attack or defence, at most a share of the item's strength (0x410B5F).</summary>
    private static bool Limit(Span<byte> r, int at, short own, int share, float strength, bool repair)
    {
        var limit = (float)((double)share * strength / 100);
        if ((double)limit * Tolerance >= own)
        {
            return false;
        }
        if (repair)
        {
            Set16(r, at, Int(I16(r, at) - ((double)own - limit)));
        }
        return true;
    }

    /// <summary>
    /// Bonuses of an item that isn't unique (0x411E20): the first must be one its type can have, all have limits by
    /// the item's level and quality.
    /// </summary>
    private bool CheckBonuses(Span<byte> r, bool repair)
    {
        var type = I32(r, Type);
        if (data.GenerationOf(type) is not { } generation)
        {
            return false;
        }
        var quality = QualityFactor(QualityOf(U32(r, Flags)));
        var gem = data.ClassOf(type) is 8 or 20;
        var changed = false;
        for (var i = 0; i < 8; i++)
        {
            var code = (int)(U32(r, Codes + 4 * i) & 0xFFFF);
            if (i == 0 && !gem)
            {
                changed |= CheckFirstBonus(r, code, generation, quality);
                if (code is < 0x348 or > 0x366)
                {
                    continue;
                }
            }
            if (code == 0)
            {
                continue;
            }
            var limits = data.LimitsOf(code);
            var factor = data.AttributeFactor((ushort)I16(r, Attributes + 2 * i));
            if (gem)
            {
                factor = (float)((double)factor * limits.Factor);
            }
            factor = (float)((double)factor / quality);
            if (code is > 0x347 and < 0x367)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(r[(Codes + 4 * i)..], (uint)code);
            }
            var value = I16(r, Values + 2 * i);
            int most;
            if ((U32(r, Codes + 4 * i) & 0xFF0000) != 0 || limits.PerLevel < 1e-5f)
            {
                var limit = (float)(Int((U32(r, Codes + 4 * i) & 0xFF0000) != 0 ? limits.Percent : limits.Most) / (double)factor);
                most = value > limit ? Int(limit) : value;
            }
            else
            {
                var limit = (float)((float)((r[Level] + 9) * (double)limits.PerLevel / factor) + 0.5);
                most = value > 1 && value > Int(limit) ? Int(limit) : value;
            }
            if (most != value)
            {
                changed = true;
                if (repair)
                {
                    Set16(r, Values + 2 * i, most);
                }
            }
            if (I16(r, Values + 2 * i) == 0)
            {
                Set16(r, Values + 2 * i, 1);
            }
        }
        return changed;
    }

    /// <summary>The first bonus: rolled anew if the type can't have it, else cut down to the most it may be.</summary>
    private bool CheckFirstBonus(Span<byte> r, int code, ItemData.Generation generation, float quality)
    {
        var at = Array.FindIndex(generation.Bonuses, b => b.Group == 0 ? (b.Code & 0xFFFF) == code : ItemData.CodesOf(b.Group).Contains(code));
        if (at < 0)
        {
            RollFirstBonus(r, generation, quality);
            return true;
        }
        var bonus = generation.Bonuses[at];
        var most = LimitRoll((float)((double)bonus.High * quality), bonus.Code, (int)(bonus.Code & 0xFFFF), bonus, r[Level], quality, code);
        if (most * (double)Tolerance + 1 >= I16(r, Values))
        {
            return false;
        }
        Set16(r, Values, Int(most));
        return true;
    }

    /// <summary>A bonus value of a kind within its code's limits; the codes below 201 and 600..798 go by level alone.</summary>
    private float LimitRoll(float value, uint flags, int limitsCode, ItemData.BonusEntry bonus, int level, float quality, int code)
    {
        var limits = data.LimitsOf(limitsCode);
        if ((flags & 0xFFFF0000) != 0)
        {
            value = (float)Math.Min(value, limits.Percent * (double)quality);
        }
        else if (limits.PerLevel < Epsilon)
        {
            value = (float)Math.Min(value, limits.Most * (double)quality);
        }
        else
        {
            value = (float)((level + 9) * (double)value * quality / 100);
        }
        value = Math.Max(value, 1);
        if (code is > 599 and < 799)
        {
            value = Math.Max((level + 9) / (bonus.LevelsPerMultiplier == 0 ? 10 : bonus.LevelsPerMultiplier), 1);
        }
        else if (code < 201)
        {
            value = Math.Max((level + 9) / (bonus.LevelsPerPoint == 0 ? 20 : bonus.LevelsPerPoint), 1);
        }
        return value;
    }

    /// <summary>A new first bonus of a kind the type can have (0x4281F0).</summary>
    private void RollFirstBonus(Span<byte> r, ItemData.Generation generation, float quality)
    {
        var dice = random ?? Random.Shared;
        foreach (var bonus in generation.Bonuses)
        {
            if (dice.Next(100) >= bonus.Chance)
            {
                continue;
            }
            var codes = ItemData.CodesOf(bonus.Group);
            var code = codes.Length > 0 ? (uint)codes[dice.Next(codes.Length)] : bonus.Code;
            var low = Math.Max((int)bonus.Low, 0);
            var high = bonus.High < 0 ? 1 : bonus.High;
            var value = bonus.Low == bonus.High ? bonus.Low : dice.Next(Math.Min(low, high), Math.Max(low, high) + 1);
            Set16(r, Attributes, bonus.Attribute);
            BinaryPrimitives.WriteUInt32LittleEndian(r[Codes..], code);
            Set16(r, Values, Int(LimitRoll((float)((double)value * quality), code, (int)(code & 0xFFFF), bonus, r[Level], quality, (int)(bonus.Code & 0xFFFF))));
            return;
        }
    }

    /// <summary>
    /// A unique item or a set's part (0x410EB5..0x411D50): the same in every hero's hands but for its level, so all
    /// its values and bonuses must be the template's at that level.
    /// </summary>
    private bool CompareUnique(Span<byte> r, ReadOnlySpan<byte> own, Span<byte> made, ReadOnlySpan<byte> template,
        ItemData.Generation? generation, bool upgraded, bool repair)
    {
        var quality = QualityOf(U32(r, Flags));
        var level = upgraded ? (float)((double)(r[NeededBefore] + 9) / data.RequiredShare - 8.5) : r[Level];
        var wanted = Math.Max((uint)Int(level), 1);
        float start = made[Level];
        var step = Math.Max(15f, (float)((double)start / 2));
        var steps = Int((double)(float)(Math.Max(made[Level], wanted) - made[Level]) / step + 0.5);
        var points = (float)((double)(float)(int)Sum(made, Resistances) + (float)(
            (I16(made, 0x1C) + I16(made, 0x24)) / 2 + (I16(made, 0x1E) + I16(made, 0x26)) / 2 +
            (I16(made, 0x20) + I16(made, 0x28)) / 2 + (I16(made, 0x22) + I16(made, 0x2A)) / 2));
        float full = generation?.Points ?? 0;
        var span = (float)((double)data.StrengthAtHundred - data.StrengthAtStart);
        for (var i = 0; i < 2; i++)
        {
            var target = (float)(((double)(float)steps * step + start) * span / 100 + data.StrengthAtStart);
            var factor = Epsilon < points ? (float)((double)target * full / 100 / points) : 1f;
            float highest = ScaledSum(made, factor, Highest);
            float lowest = ScaledSum(made, factor, Lowest);
            var sum = highest == 0 ? lowest : (float)(((double)lowest + highest) / 2);
            foreach (var at in Resistances)
            {
                sum = (float)((double)Int((double)I16(made, at) * factor + 0.5) + sum);
            }
            sum = (float)((double)(float)((double)sum * 100 / full) - data.StrengthAtStart);
            sum = Math.Max(sum, 1);
            var reached = (uint)Int((double)sum * 100 / span + 0.5);
            if (reached < wanted - 1)
            {
                steps++;
            }
            else if (reached > wanted + 1)
            {
                steps--;
            }
            else
            {
                break;
            }
        }
        steps = Math.Clamp(steps, 0, 16);
        Scale(made, Int((double)(float)steps * step + start), quality);

        var changed = false;
        foreach (var at in Scaled)
        {
            int has = I16(own, at), should = I16(made, at);
            if (((double)should * StrictTolerance < has || (double)should / StrictTolerance > has) && Math.Abs(should - has) > 1)
            {
                changed = true;
                if (repair)
                {
                    Set16(r, at, I16(r, at) + should - has);
                }
            }
        }
        foreach (var at in new[] { Level, Needed })
        {
            if (made[at] / (double)StrictTolerance > r[at])
            {
                changed = true;
                if (repair)
                {
                    r[at] = made[at];
                }
            }
        }
        BinaryPrimitives.WriteUInt32LittleEndian(r[Flags..], U32(r, Flags) | Unique);
        for (var i = 0; i < 8; i++)
        {
            var value = I16(r, Values + 2 * i);
            var limit = I16(made, Values + 2 * i);
            if (I16(r, Attributes + 2 * i) != I16(made, Attributes + 2 * i) || U32(r, Codes + 4 * i) != U32(made, Codes + 4 * i))
            {
                Set16(r, Attributes + 2 * i, I16(made, Attributes + 2 * i));
                BinaryPrimitives.WriteUInt32LittleEndian(r[(Codes + 4 * i)..], U32(made, Codes + 4 * i));
            }
            else if (limit == 0 || (limit > 0 ? limit * (double)Tolerance : limit / (double)Tolerance) + 1 >= value)
            {
                continue;
            }
            Set16(r, Values + 2 * i, limit);
            changed = true;
        }
        var classes = U32(template, Flags) & HeroClasses;
        if (classes != HeroClasses && classes != 0 && classes != (U32(r, Flags) & HeroClasses))
        {
            if (repair)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(r[Flags..], U32(r, Flags) & ~HeroClasses | classes);
            }
            changed = true;
        }
        return changed;
    }

    /// <summary>Brings a template to a level and a quality (0x41CA40).</summary>
    private void Scale(Span<byte> r, int level, int quality)
    {
        if (data.ClassOf(I32(r, Type)) == Upgrade || data.GenerationOf(I32(r, Type)) is not { } generation)
        {
            return;
        }
        var before = r[Level];
        var target = (float)(((double)data.StrengthAtHundred - data.StrengthAtStart) * (float)(uint)Math.Max(level, before) / 100 + data.StrengthAtStart);
        var points = (float)((double)(float)(int)Sum(r, Resistances) + Damage(r));
        var factor = Epsilon < points ? (float)((double)(float)generation.Points * target / 100 / points) : 1f;
        foreach (var at in Scaled)
        {
            Set16(r, at, Int((double)I16(r, at) * factor + 0.5));
        }

        // What rounding took goes to the first kind of damage or resistance the item has.
        var damage = Damage(r);
        var has = (float)((double)(float)(int)Sum(r, Resistances) + damage);
        var wants = (float)((double)(float)generation.Points * target / 100);
        if (has + 0.5 < wants)
        {
            var missing = Int((float)((float)((double)wants - has) + 0.5));
            foreach (var at in damage != 0 ? Highest : Resistances)
            {
                if (I16(r, at) != 0)
                {
                    Set16(r, at, I16(r, at) + missing);
                    break;
                }
            }
        }
        BinaryPrimitives.WriteUInt32LittleEndian(r[Flags..], (U32(r, Flags) | 0x20000000) & ~LevelKnown);
        SetLevel(data, r);
        BinaryPrimitives.WriteUInt32LittleEndian(r[Flags..], U32(r, Flags) | (uint)(quality + 1) << 24);

        var better = QualityFactor(quality);
        var inverse = (float)(1.0 / better);
        for (var i = 0; i < 8; i++)
        {
            var code = U32(r, Codes + 4 * i);
            var limits = data.LimitsOf((int)(code & 0xFFFF));
            int value = I16(r, Values + 2 * i);
            if ((code & 0xFFFF) == 0 || (code & 0xFF0000) != 0 || limits.PerLevel < 1e-5f)
            {
                Set16(r, Values + 2 * i, Int((double)value * better + 0.5));
                continue;
            }
            // As many steps of it as it had, at the new level.
            var steps = Int((double)value / ((double)(float)(before + 9) * limits.Scale) + 0.5);
            float now = r[Level] + 9;
            float all = (uint)((r[Level] + 9) * steps);
            var raised = Int(Math.Max(1f, (float)Math.Min((double)now * limits.PerLevel / inverse, (double)all * limits.Scale / inverse)));
            if ((uint)raised > (uint)value)
            {
                Set16(r, Values + 2 * i, raised);
            }
        }
        BinaryPrimitives.WriteInt32LittleEndian(r[Price..], 0);
    }

    /// <summary>
    /// Works out an item's level from its damage and resistances and the level its wearer needs from that (0x426D80,
    /// which also gives the price, not needed here).
    /// </summary>
    public static void SetLevel(ItemData data, Span<byte> r)
    {
        var type = I32(r, Type);
        var basic = data.BaseOf(type);
        if (data.ClassOf(basic) is Potion or 16 || basic is >= 5132 and <= 5135)
        {
            return;
        }
        var flags = U32(r, Flags);
        var highest = Sum(r, Highest);
        var lowest = Sum(r, Lowest);
        var damage = lowest != 0 ? (float)((double)(float)(lowest + highest) / 2) : highest;
        var strength = Math.Max(1f, (float)((double)(float)Sum(r, Resistances) + damage));
        if (data.GenerationOf(basic) is { } generation)
        {
            strength = (float)((double)strength * 100 / generation.Points);
        }
        strength = (float)((double)strength - data.StrengthAtStart);
        strength = strength > 1 ? strength : 1;
        if ((flags & LevelKnown) == 0)
        {
            var level = (float)((double)strength * 100 / ((double)data.StrengthAtHundred - data.StrengthAtStart));
            r[Level] = (byte)Math.Max((byte)Int(255 < level ? 255 : (float)((double)level + 0.5)), (byte)1);
        }
        if (data.ClassOf(type) == Upgrade)
        {
            r[Level] = 1;
        }
        if (type == 824)
        {
            flags &= ~0x3Fu;
        }
        if (type is 1820 or 3268)
        {
            r[0x1A] = 0;
        }
        r.Slice(Needed + 1, 4).Clear();
        r[Needed] = (byte)Int(Math.Max(1f, (float)((double)(r[Level] + 9) * data.RequiredShare - 8.5)));
        if ((flags & LevelKnown) == 0 && r[NeededBefore] != 0)
        {
            r[NeededBefore] = r[Needed];
        }
        BinaryPrimitives.WriteUInt32LittleEndian(r[Flags..], flags | LevelKnown);
    }

    private static float Damage(ReadOnlySpan<byte> r) =>
        (float)((I16(r, 0x22) + I16(r, 0x2A)) / 2.0 + (I16(r, 0x20) + I16(r, 0x28)) / 2.0 +
            (I16(r, 0x1E) + I16(r, 0x26)) / 2.0 + (I16(r, 0x1C) + I16(r, 0x24)) / 2.0);

    /// <summary>An item's quality from its flags, 0 for plain to 4.</summary>
    private static int QualityOf(uint flags) => (flags >> 24 & 0xF) is >= 2 and <= 5 and var q ? (int)q - 1 : 0;

    private static float QualityFactor(int quality) => quality switch { 1 => 1.33f, 2 => 1.66f, 3 => 2f, 4 => 2.33f, _ => 1f };

    /// <summary>The highest damage of each kind is never below its lowest (0x41AAC0).</summary>
    private static void OrderDamage(Span<byte> r)
    {
        for (var i = 0; i < 4; i++)
        {
            short high = I16(r, Highest[i]), low = I16(r, Lowest[i]);
            if (high < low)
            {
                Set16(r, Highest[i], low);
                Set16(r, Lowest[i], high);
            }
        }
    }

    /// <summary>Takes an upgrade's points off a sum and off the item's value, neither below 0 (compared unsigned).</summary>
    private static void TakeOff(ref uint sum, Span<byte> own, int at, int points)
    {
        points = (short)points;
        sum = (uint)points > sum ? 0 : sum - (uint)points;
        int value = I16(own, at);
        Set16(own, at, (uint)points > (uint)value ? 0 : value - points);
    }

    private static uint Sum(ReadOnlySpan<byte> r, int[] offsets)
    {
        var sum = 0;
        foreach (var at in offsets)
        {
            sum += I16(r, at);
        }
        return (uint)sum;
    }

    private static uint ScaledSum(ReadOnlySpan<byte> r, float factor, int[] offsets)
    {
        var sum = 0;
        foreach (var at in offsets)
        {
            sum += Int((double)I16(r, at) * factor + 0.5);
        }
        return (uint)sum;
    }

    /// <summary>The original's float to integer conversion (0x5100E0): towards zero, the low 32 bits of a 64-bit one.</summary>
    private static int Int(double value) => unchecked((int)(long)value);

    private static int I32(ReadOnlySpan<byte> r, int at) => BinaryPrimitives.ReadInt32LittleEndian(r[at..]);
    private static uint U32(ReadOnlySpan<byte> r, int at) => BinaryPrimitives.ReadUInt32LittleEndian(r[at..]);
    private static short I16(ReadOnlySpan<byte> r, int at) => BinaryPrimitives.ReadInt16LittleEndian(r[at..]);
    private static void Set16(Span<byte> r, int at, int value) => BinaryPrimitives.WriteInt16LittleEndian(r[at..], unchecked((short)value));
}
