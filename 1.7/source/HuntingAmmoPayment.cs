using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Caravan_Sustenance
{
    internal sealed class HuntingAmmoPayment
    {
        public const string InsufficientAmmo = "CaravanSustenance.Reason.CEInsufficientAmmo";
        public const string UnsupportedReserve = "CaravanSustenance.Reason.CEUnsupportedReserve";
        public const string PlacementFailed = "CaravanSustenance.Reason.CEHuntPlacementFailed";

        private readonly record struct ReserveStack(Pawn Pawn, ThingOwner Owner, Thing Thing, int Count,
            bool Standard, long MagazineUnits);

        private readonly record struct ReserveDebit(ReserveStack Stack, int Count);

        private sealed class StagedDebit
        {
            public ReserveDebit Debit;
            public int OriginalCount;
            public Thing Taken;
        }

        internal sealed class Inventory
        {
            private readonly Dictionary<ThingDef, List<ReserveStack>> stacks =
                new Dictionary<ThingDef, List<ReserveStack>>(ReferenceEqualityComparer.Instance);

            public Inventory(List<Pawn> pawns, HashSet<ThingDef> compatible)
            {
                HashSet<ThingOwner> seen = new HashSet<ThingOwner>();
                foreach (Pawn pawn in pawns)
                {
                    ThingOwner owner = pawn.inventory?.innerContainer;
                    if (owner == null || !seen.Add(owner))
                    {
                        continue;
                    }
                    foreach (Thing item in owner)
                    {
                        if (!compatible.Contains(item.def) || item.Destroyed || item.stackCount <= 0)
                        {
                            continue;
                        }
                        if (!stacks.TryGetValue(item.def, out List<ReserveStack> matches))
                        {
                            matches = new List<ReserveStack>();
                            stacks.Add(item.def, matches);
                        }
                        int units = CombatExtendedHuntingCompat.AmmoUnits(item.def);
                        CompApparelReloadable reloadable = item.TryGetComp<CompApparelReloadable>();
                        bool standard = units == 1 && reloadable == null && !CombatExtendedHuntingCompat.HasPartialUnload(item.def);
                        long magazineUnits = reloadable != null ? Math.Max(0, reloadable.RemainingCharges) : (long)Math.Max(0, units) * item.stackCount;
                        matches.Add(new ReserveStack(pawn, owner, item, item.stackCount, standard, magazineUnits));
                    }
                }
                foreach (List<ReserveStack> matches in stacks.Values)
                {
                    matches.Sort((left, right) =>
                    {
                        int order = left.Pawn.thingIDNumber.CompareTo(right.Pawn.thingIDNumber);
                        return order != 0 ? order : left.Thing.thingIDNumber.CompareTo(right.Thing.thingIDNumber);
                    });
                }
            }

            public string Price(HuntingAmmoWeapon weapon, int shots, HuntingAmmoPayment payment = null)
            {
                int remainingShots = shots;
                if (weapon.LoadedUnits > 0 && weapon.AmmoInPriorityOrder.Exists(def => def == weapon.CurrentAmmo))
                {
                    // CE clamps the last loaded shot to the units left in the magazine.
                    int loadedShots = Math.Min(shots, 1 + (weapon.LoadedUnits - 1) / weapon.UnitsPerShot);
                    remainingShots -= loadedShots;
                    if (payment != null)
                    {
                        payment.magazineDebit = (int)Math.Min(weapon.LoadedUnits, (long)loadedShots * weapon.UnitsPerShot);
                    }
                }

                long extraShotsFromSpecialAmmo = 0;
                foreach (ThingDef def in weapon.AmmoInPriorityOrder)
                {
                    if (remainingShots == 0)
                    {
                        return null;
                    }
                    if (!stacks.TryGetValue(def, out List<ReserveStack> matches))
                    {
                        continue;
                    }
                    long availableUnits = 0;
                    long specialUnits = 0;
                    foreach (ReserveStack stack in matches)
                    {
                        if (!weapon.HasMagazine || stack.Standard)
                        {
                            availableUnits += stack.Count;
                        }
                        else
                        {
                            specialUnits += stack.MagazineUnits;
                        }
                    }
                    long availableShots = availableUnits / weapon.UnitsPerShot;
                    extraShotsFromSpecialAmmo += (availableUnits + specialUnits) / weapon.UnitsPerShot - availableShots;
                    int fundedShots = (int)Math.Min(remainingShots, availableShots);
                    remainingShots -= fundedShots;
                    if (fundedShots > 0 && payment != null)
                    {
                        payment.AddReserveDebits(matches, (long)fundedShots * weapon.UnitsPerShot);
                    }
                }

                if (remainingShots == 0)
                {
                    return null;
                }
                return extraShotsFromSpecialAmmo >= remainingShots ? UnsupportedReserve : InsufficientAmmo;
            }
        }

        private readonly Pawn shooter;
        private readonly HuntAttack attack;
        private readonly ThingWithComps equipment;
        private readonly int shots;
        private readonly List<ReserveDebit> reserve = new List<ReserveDebit>();
        private int magazineDebit;

        public HuntingAmmoPayment(Pawn shooter, HuntAttack attack, int shots)
        {
            this.shooter = shooter;
            this.attack = attack;
            equipment = attack.Verb.EquipmentSource;
            this.shots = shots;
        }

        public static int ShotsFor(PawnKindDef prey)
        {
            float scale = prey?.race?.race?.baseHealthScale ?? 1f;
            if (!float.IsFinite(scale) || scale <= 0f) scale = 1f;
            if (scale <= 0.5f) return 1;
            if (scale <= 1f) return 2;
            if (scale <= 2f) return 3;
            return scale <= 4f ? 4 : 5;
        }

        private void AddReserveDebits(List<ReserveStack> stacks, long count)
        {
            // The index is already ordered by pawn ID and then stack ID.
            foreach (bool ownInventory in new[] { true, false })
            {
                foreach (ReserveStack stack in stacks)
                {
                    if ((stack.Pawn == shooter) != ownInventory || (attack.Ammo.HasMagazine && !stack.Standard))
                    {
                        continue;
                    }
                    int take = (int)Math.Min(stack.Count, count);
                    reserve.Add(new ReserveDebit(stack, take));
                    count -= take;
                    if (count == 0)
                    {
                        return;
                    }
                }
            }
        }

        public void AppendTooltip(StringBuilder tooltip)
        {
            tooltip.AppendLine();
            tooltip.Append(shots == 1
                ? "CaravanSustenance.Tooltip.CEShooterOneShot".Translate(shooter.LabelShortCap)
                : "CaravanSustenance.Tooltip.CEShooter".Translate(shooter.LabelShortCap, shots));
            if (magazineDebit > 0)
            {
                tooltip.AppendLine();
                tooltip.Append("CaravanSustenance.Tooltip.CELoadedAmmo".Translate(attack.Ammo.CurrentAmmo.LabelCap, magazineDebit));
            }
            foreach (IGrouping<ThingDef, ReserveDebit> group in reserve.GroupBy<ReserveDebit, ThingDef>(
                debit => debit.Stack.Thing.def, ReferenceEqualityComparer.Instance))
            {
                tooltip.AppendLine();
                tooltip.Append("CaravanSustenance.Tooltip.CEReserveAmmo".Translate(group.Key.LabelCap, group.Sum(debit => (long)debit.Count).ToString()));
            }
        }

        // A null reason means the products and payment both committed.
        public string Deliver(Caravan caravan, List<Pawn> pawns, List<Thing> products)
        {
            HuntingAmmoWeapon weapon = attack.Ammo;
            if (products.Count == 0)
            {
                return PlacementFailed;
            }

            List<StagedDebit> staged = new List<StagedDebit>();
            HashSet<Pawn> changedInventories = new HashSet<Pawn>();
            bool magazineChanged = false;
            bool committed = false;
            string failure = InsufficientAmmo;
            try
            {
                if (attack.Verb.EquipmentSource != equipment || weapon.Component.parent?.Destroyed != false
                    || (weapon.HasMagazine && CombatExtendedHuntingCompat.MagazineCount(weapon.Component) != weapon.LoadedUnits)
                    || reserve.Any(debit => !CanTake(debit)))
                {
                    return failure;
                }
                foreach (ReserveDebit debit in reserve)
                {
                    if (!CanTake(debit))
                    {
                        return failure;
                    }
                    // Record the original before Take, since a full removal can throw after detaching it.
                    StagedDebit entry = new StagedDebit { Debit = debit, OriginalCount = debit.Stack.Thing.stackCount };
                    staged.Add(entry);
                    changedInventories.Add(debit.Stack.Pawn);
                    entry.Taken = debit.Stack.Owner.Take(debit.Stack.Thing, debit.Count);
                    if (entry.Taken == null || entry.Taken.Destroyed || entry.Taken.holdingOwner != null || entry.Taken.stackCount != debit.Count)
                    {
                        return failure;
                    }
                }
                if (magazineDebit > 0)
                {
                    if (CombatExtendedHuntingCompat.MagazineCount(weapon.Component) != weapon.LoadedUnits)
                    {
                        return failure;
                    }
                    magazineChanged = true;
                    int remaining = weapon.LoadedUnits - magazineDebit;
                    CombatExtendedHuntingCompat.SetMagazineCount(weapon.Component, remaining);
                    if (CombatExtendedHuntingCompat.MagazineCount(weapon.Component) != remaining)
                    {
                        return failure;
                    }
                }

                failure = PlacementFailed;
                if (!TryPlaceProducts(pawns, products, changedInventories))
                {
                    return failure;
                }
                committed = true;
                return null;
            }
            catch (Exception ex)
            {
                LogHuntError(ex, "staging the ammunition-paid harvest");
                return failure;
            }
            finally
            {
                if (committed)
                {
                    foreach (StagedDebit entry in staged)
                    {
                        DisposeThing(entry.Taken);
                    }
                }
                else
                {
                    foreach (Thing product in products)
                    {
                        DisposeThing(product);
                    }
                    if (magazineChanged)
                    {
                        RunCleanup(() => CombatExtendedHuntingCompat.SetMagazineCount(weapon.Component, weapon.LoadedUnits),
                            "restoring the CE magazine");
                        changedInventories.Add(shooter);
                    }
                    for (int i = staged.Count - 1; i >= 0; i--)
                    {
                        StagedDebit entry = staged[i];
                        RunCleanup(() => RestoreDebit(entry), "restoring caravan ammunition");
                    }
                }
                foreach (Pawn pawn in changedInventories)
                {
                    RunCleanup(() => CombatExtendedHuntingCompat.RefreshInventory(pawn), "refreshing a CE inventory");
                }
                RunCleanup(caravan.RecacheInventory, "refreshing caravan inventory");
            }
        }

        private static bool CanTake(ReserveDebit debit)
        {
            ReserveStack stack = debit.Stack;
            return stack.Pawn.inventory?.innerContainer == stack.Owner && stack.Thing.holdingOwner == stack.Owner
                && stack.Owner.Contains(stack.Thing) && !stack.Thing.Destroyed && stack.Thing.stackCount >= debit.Count;
        }

        private static bool TryPlaceProducts(List<Pawn> pawns, List<Thing> products, HashSet<Pawn> changedInventories)
        {
            List<Pawn> candidates = pawns.Where(pawn => pawn.inventory?.innerContainer != null).Distinct().ToList();
            List<Pawn> rejected = new List<Pawn>();
            List<(Thing Product, ThingOwner Receiver, int Count)> placed = new List<(Thing, ThingOwner, int)>();
            foreach (Thing product in products)
            {
                rejected.Clear();
                int count = product.stackCount;
                while (true)
                {
                    Pawn pawn = CaravanInventoryUtility.FindPawnToMoveInventoryTo(product, candidates, rejected);
                    if (pawn == null)
                    {
                        return false;
                    }
                    ThingOwner owner = pawn.inventory.innerContainer;
                    changedInventories.Add(pawn);
                    if (owner.TryAdd(product, canMergeWithExistingStacks: false))
                    {
                        placed.Add((product, owner, count));
                        break;
                    }
                    if (product.holdingOwner != null || product.Destroyed || product.stackCount != count)
                    {
                        return false;
                    }
                    rejected.Add(pawn);
                }
            }
            return placed.All(entry => entry.Product.holdingOwner == entry.Receiver && entry.Receiver.Contains(entry.Product)
                && !entry.Product.Destroyed && entry.Product.stackCount == entry.Count);
        }

        private static void RestoreDebit(StagedDebit entry)
        {
            ReserveStack stack = entry.Debit.Stack;
            Thing original = stack.Thing;
            Thing taken = entry.Taken;
            if (taken == null && entry.OriginalCount == entry.Debit.Count)
            {
                taken = original;
            }
            if (original.holdingOwner == stack.Owner && stack.Owner.Contains(original))
            {
                if (taken == original)
                {
                    return;
                }
                // A partial split can throw in PostSplitOff, before Take returns the detached item.
                if (original.stackCount == entry.OriginalCount - entry.Debit.Count)
                {
                    if (taken != null && taken.holdingOwner != null)
                    {
                        Detach(taken);
                        if (taken.holdingOwner != null)
                        {
                            throw new InvalidOperationException($"Could not detach {taken} while restoring {stack.Pawn}'s ammunition.");
                        }
                    }
                    original.stackCount = entry.OriginalCount;
                    DisposeThing(taken);
                    return;
                }
            }
            if (taken != null && !taken.Destroyed)
            {
                Detach(taken);
                if (taken.holdingOwner == stack.Owner && stack.Owner.Contains(taken))
                {
                    return;
                }
                if (!stack.Owner.TryAdd(taken, canMergeWithExistingStacks: false)
                    && !stack.Owner.TryAdd(taken))
                {
                    throw new InvalidOperationException($"Could not restore {taken} to {stack.Pawn}.");
                }
            }
        }

        public static void DisposeThing(Thing thing)
        {
            if (thing == null || thing.Destroyed)
            {
                return;
            }
            Detach(thing);
            RunCleanup(() => thing.Destroy(), "disposing of a hunt item");
        }

        private static void Detach(Thing thing)
        {
            if (thing.holdingOwner is ThingOwner owner)
            {
                RunCleanup(() => owner.Remove(thing), "detaching a staged hunt item");
            }
        }

        public static void RunCleanup(Action action, string context)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                LogHuntError(ex, context);
            }
        }

        private static void LogHuntError(Exception ex, string context)
        {
            Log.ErrorOnce($"[Caravan Sustenance] Error {context}: {ex}", Gen.HashCombineInt(0x29fec2, context.GetHashCode()));
        }
    }
}
