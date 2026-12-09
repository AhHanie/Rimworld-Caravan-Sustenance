using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace Caravan_Sustenance
{
    internal readonly record struct HuntAttack(Verb Verb, HuntingAmmoWeapon Ammo = null, string PauseKey = null);

    internal sealed class HuntingAmmoWeapon
    {
        public ThingComp Component;
        public ThingDef CurrentAmmo;
        public int LoadedUnits;
        public int UnitsPerShot;
        public bool HasMagazine;
        public readonly List<ThingDef> AmmoInPriorityOrder = new List<ThingDef>();
    }

    internal static class CombatExtendedHuntingCompat
    {
        internal const string CompatibilityPause = "CaravanSustenance.Reason.CECompatibility";

        private static readonly Lazy<CombatExtendedApi> Api = new Lazy<CombatExtendedApi>(Bind);
        private static Type projectileVerbType;
        private static Type ammoCompType;
        private static bool identificationFailed;

        public static bool Active => Api.Value != null || projectileVerbType != null || ammoCompType != null || identificationFailed;

        public static bool NeedsReadOnlyCheck(Verb verb)
        {
            return verb != null && Active && (identificationFailed || projectileVerbType?.IsInstanceOfType(verb) == true
                || FindEquipmentAmmo(verb.EquipmentSource) != null);
        }

        public static HuntAttack InspectAttack(Verb verb)
        {
            if (verb == null || verb.verbProps.IsMeleeAttack)
            {
                return default;
            }
            CombatExtendedApi api = Api.Value;
            if (identificationFailed)
            {
                return new HuntAttack(verb, PauseKey: CompatibilityPause);
            }

            ThingWithComps equipment = verb.EquipmentSource;
            bool ceProjectile = projectileVerbType?.IsInstanceOfType(verb) == true;
            ThingComp equipmentAmmo = ceProjectile ? null : FindEquipmentAmmo(equipment);
            if (!ceProjectile && equipmentAmmo == null)
            {
                return verb.Available() ? new HuntAttack(verb) : default;
            }
            if (api == null)
            {
                return new HuntAttack(verb, PauseKey: CompatibilityPause);
            }

            try
            {
                if (!PassesVerbGuards(verb, equipment, ceProjectile))
                {
                    return default;
                }
                bool hasCeProperties = api.VerbPropertiesType.IsInstanceOfType(verb.verbProps);
                if (ceProjectile && !hasCeProperties)
                {
                    return new HuntAttack(verb, PauseKey: CompatibilityPause);
                }
                ThingComp comp = ceProjectile ? api.GetVerbAmmo(verb) : equipmentAmmo;
                IList<ThingDef> disallowed = hasCeProperties
                    ? api.GetDisallowedProjectiles(verb.verbProps)
                    : null;
                if (comp == null || !api.UsesAmmo(comp))
                {
                    if (ceProjectile)
                    {
                        return UsableProjectile(api.GetProjectile(verb), disallowed)
                            ? new HuntAttack(verb)
                            : new HuntAttack(verb, PauseKey: CompatibilityPause);
                    }
                    return verb.Available() ? new HuntAttack(verb) : default;
                }

                HuntingAmmoWeapon ammo = ReadAmmoWeapon(api, verb, comp, disallowed);
                return ammo == null ? new HuntAttack(verb, PauseKey: CompatibilityPause) : new HuntAttack(verb, ammo);
            }
            catch (Exception ex)
            {
                Log.WarningOnce($"[Caravan Sustenance] Could not read CE hunting attack {equipment?.def.defName ?? verb.GetType().Name}: {ex.Message}",
                    Gen.HashCombineInt(0x29fec1, (equipment?.def.defName ?? verb.GetType().FullName).GetHashCode()));
                return new HuntAttack(verb, PauseKey: CompatibilityPause);
            }
        }

        private static ThingComp FindEquipmentAmmo(ThingWithComps equipment)
        {
            if (ammoCompType != null && equipment != null)
            {
                foreach (ThingComp comp in equipment.AllComps)
                {
                    if (ammoCompType.IsInstanceOfType(comp))
                    {
                        return comp;
                    }
                }
            }
            return null;
        }

        private static bool PassesVerbGuards(Verb verb, ThingWithComps equipment, bool ceProjectile)
        {
            // Verb_ShootCE.Available can start a map reload. Check its base guards directly.
            float fuelPerShot = verb.verbProps.consumeFuelPerShot;
            if (fuelPerShot > 0f && verb.Caster.TryGetComp<CompRefuelable>() is CompRefuelable fuel && fuel.Fuel < fuelPerShot)
            {
                return false;
            }
            if (equipment?.GetComp<CompApparelVerbOwner>() is CompApparelVerbOwner apparel && !apparel.CanBeUsed(out _))
            {
                return false;
            }
            if (verb.CasterIsPawn && equipment != null && EquipmentUtility.RolePreventsFromUsing(verb.CasterPawn, equipment, out _))
            {
                return false;
            }
            if (verb.ApparelPreventsShooting())
            {
                return false;
            }
            Pawn caster = verb.CasterPawn;
            return !ceProjectile || caster?.Spawned != true || caster.Faction == Faction.OfPlayer
                || verb.verbProps.ai_ProjectileLaunchingIgnoresMeleeThreats
                || !caster.mindState.MeleeThreatStillThreat
                || !caster.mindState.meleeThreat.Position.AdjacentTo8WayOrInside(caster.Position);
        }

        private static HuntingAmmoWeapon ReadAmmoWeapon(CombatExtendedApi api, Verb verb, ThingComp comp, IList<ThingDef> disallowed)
        {
            if (comp.parent == null || comp.parent.Destroyed)
            {
                return null;
            }
            Def ammoSet = api.GetAmmoSet(comp);
            IEnumerable links = ammoSet == null ? null : api.GetAmmoLinks(ammoSet);
            if (links == null)
            {
                return null;
            }

            HuntingAmmoWeapon weapon = new HuntingAmmoWeapon { Component = comp, HasMagazine = api.HasMagazine(comp) };
            if (weapon.HasMagazine)
            {
                if (!api.VerbPropertiesType.IsInstanceOfType(verb.verbProps))
                {
                    return null;
                }
                Def configuredSet = api.GetConfiguredAmmoSet(api.GetAmmoProps(comp));
                int setUnits = configuredSet == null ? 1 : api.GetSetUnits(configuredSet);
                int shotUnits = unchecked(setUnits * api.GetVerbUnits(verb.verbProps));
                weapon.UnitsPerShot = Math.Max(1, shotUnits);
                weapon.LoadedUnits = api.GetMagazineCount(comp);
            }
            else
            {
                weapon.UnitsPerShot = 1;
            }

            HashSet<ThingDef> seen = new HashSet<ThingDef>(ReferenceEqualityComparer.Instance);
            foreach (object link in links)
            {
                if (link == null)
                {
                    continue;
                }
                ThingDef ammo = api.GetLinkAmmo(link);
                if (ammo != null && seen.Add(ammo) && UsableProjectile(api.GetLinkProjectile(link), disallowed))
                {
                    weapon.AmmoInPriorityOrder.Add(ammo);
                }
            }
            if (weapon.AmmoInPriorityOrder.Count == 0)
            {
                return null;
            }
            weapon.CurrentAmmo = api.GetCurrentAmmo(comp);
            Prefer(weapon.AmmoInPriorityOrder, weapon.CurrentAmmo);
            Prefer(weapon.AmmoInPriorityOrder, api.GetSelectedAmmo(comp));
            return weapon;
        }

        private static bool UsableProjectile(ThingDef projectile, IList<ThingDef> disallowed)
        {
            return projectile?.projectile != null && disallowed?.Contains(projectile) != true;
        }

        private static void Prefer(List<ThingDef> ammo, ThingDef preferred)
        {
            int index = ammo.FindIndex(def => def == preferred);
            if (index > 0)
            {
                ammo.RemoveAt(index);
                ammo.Insert(0, preferred);
            }
        }

        public static int AmmoUnits(ThingDef ammo) => Api.Value.GetAmmoUnits(ammo);

        public static bool HasPartialUnload(ThingDef ammo) => Api.Value.GetPartialUnload(ammo) != null;

        public static int MagazineCount(ThingComp comp) => Api.Value.GetMagazineCount(comp);

        public static void SetMagazineCount(ThingComp comp, int count) => Api.Value.SetMagazineCount(comp, count);

        public static void RefreshInventory(Pawn pawn) => Api.Value.RefreshInventory(pawn);

        private static CombatExtendedApi Bind()
        {
            if (ModLister.GetActiveModWithIdentifier("CETeam.CombatExtended", ignorePostfix: true) == null)
            {
                return null;
            }

            try
            {
                projectileVerbType = FindType("Verb_LaunchProjectileCE", typeof(Verb));
                ammoCompType = FindType("CompAmmoUser", typeof(ThingComp));
                return new CombatExtendedApi(projectileVerbType, ammoCompType);
            }
            catch (Exception ex)
            {
                identificationFailed = projectileVerbType == null || ammoCompType == null;
                Log.Warning($"[Caravan Sustenance] Combat Extended hunting compatibility could not bind: {ex.Message}");
                return null;
            }
        }

        private static Type FindType(string name, Type baseType)
        {
            Type type = AccessTools.TypeByName("CombatExtended." + name);
            return type != null && baseType.IsAssignableFrom(type)
                ? type
                : throw new TypeLoadException("CombatExtended." + name);
        }

        private sealed class CombatExtendedApi
        {
            public readonly Type VerbPropertiesType;
            public readonly Func<Verb, ThingComp> GetVerbAmmo;
            public readonly Func<Verb, ThingDef> GetProjectile;
            public readonly Func<ThingComp, bool> UsesAmmo;
            public readonly Func<ThingComp, bool> HasMagazine;
            public readonly Func<ThingComp, int> GetMagazineCount;
            public readonly Action<ThingComp, int> SetMagazineCount;
            public readonly Func<ThingComp, ThingDef> GetCurrentAmmo;
            public readonly Func<ThingComp, ThingDef> GetSelectedAmmo;
            public readonly Func<ThingComp, Def> GetAmmoSet;
            public readonly Func<ThingComp, CompProperties> GetAmmoProps;
            public readonly Func<CompProperties, Def> GetConfiguredAmmoSet;
            public readonly Func<Def, IEnumerable> GetAmmoLinks;
            public readonly Func<object, ThingDef> GetLinkAmmo;
            public readonly Func<object, ThingDef> GetLinkProjectile;
            public readonly Func<Def, int> GetSetUnits;
            public readonly Func<VerbProperties, int> GetVerbUnits;
            public readonly Func<VerbProperties, IList<ThingDef>> GetDisallowedProjectiles;
            public readonly Func<ThingDef, int> GetAmmoUnits;
            public readonly Func<ThingDef, ThingDef> GetPartialUnload;
            public readonly Action<Pawn> RefreshInventory;

            public CombatExtendedApi(Type verb, Type comp)
            {
                Type ammoSet = FindType("AmmoSetDef", typeof(Def));
                Type ammoProps = FindType("CompProperties_AmmoUser", typeof(CompProperties));
                Type link = FindType("AmmoLink", typeof(object));
                Type ammoDef = FindType("AmmoDef", typeof(ThingDef));
                VerbPropertiesType = FindType("VerbPropertiesCE", typeof(VerbProperties));

                GetVerbAmmo = Read<Verb, ThingComp>(verb, "CompAmmo", comp);
                GetProjectile = Read<Verb, ThingDef>(verb, "Projectile");
                UsesAmmo = Read<ThingComp, bool>(comp, "UseAmmo");
                HasMagazine = Read<ThingComp, bool>(comp, "HasMagazine");
                GetMagazineCount = Read<ThingComp, int>(comp, "CurMagCount");
                PropertyInfo magazine = comp.GetProperty("CurMagCount");
                MethodInfo setter = magazine?.GetSetMethod();
                if (setter == null || setter.IsStatic || setter.ReturnType != typeof(void))
                {
                    throw new MissingMethodException(comp.FullName, "set_CurMagCount");
                }
                ParameterExpression instance = Expression.Parameter(typeof(ThingComp));
                ParameterExpression count = Expression.Parameter(typeof(int));
                SetMagazineCount = Expression.Lambda<Action<ThingComp, int>>(
                    Expression.Call(Expression.Convert(instance, comp), setter, count), instance, count).Compile();
                GetCurrentAmmo = Read<ThingComp, ThingDef>(comp, "CurrentAmmo", ammoDef);
                GetSelectedAmmo = Read<ThingComp, ThingDef>(comp, "SelectedAmmo", ammoDef);
                GetAmmoSet = Read<ThingComp, Def>(comp, "CurAmmoSet", ammoSet);
                GetAmmoProps = Read<ThingComp, CompProperties>(comp, "Props", ammoProps);
                GetConfiguredAmmoSet = Read<CompProperties, Def>(ammoProps, "ammoSet", ammoSet);
                GetAmmoLinks = Read<Def, IEnumerable>(ammoSet, "ammoTypes", typeof(IEnumerable<>).MakeGenericType(link));
                GetLinkAmmo = Read<object, ThingDef>(link, "ammo", ammoDef);
                GetLinkProjectile = Read<object, ThingDef>(link, "projectile");
                GetSetUnits = Read<Def, int>(ammoSet, "ammoConsumedPerShot");
                GetVerbUnits = Read<VerbProperties, int>(VerbPropertiesType, "ammoConsumedPerShotCount");
                GetDisallowedProjectiles = Read<VerbProperties, IList<ThingDef>>(VerbPropertiesType, "disallowedProjectileDefs");
                GetAmmoUnits = Read<ThingDef, int>(ammoDef, "ammoCount");
                GetPartialUnload = Read<ThingDef, ThingDef>(ammoDef, "partialUnloadAmmoDef");

                Type utility = FindType("CE_Utility", typeof(object));
                MethodInfo refresh = utility.GetMethod("TryUpdateInventory", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(Pawn) }, null);
                if (refresh == null || refresh.ReturnType != typeof(void))
                {
                    throw new MissingMethodException(utility.FullName, "TryUpdateInventory(Pawn)");
                }
                RefreshInventory = refresh.CreateDelegate<Action<Pawn>>();
            }

            private static Func<TInstance, TResult> Read<TInstance, TResult>(Type owner, string member, Type expected = null)
            {
                ParameterExpression instance = Expression.Parameter(typeof(TInstance));
                UnaryExpression target = Expression.Convert(instance, owner);
                PropertyInfo property = owner.GetProperty(member, BindingFlags.Public | BindingFlags.Instance);
                Expression value;
                if (property?.GetGetMethod() != null)
                {
                    value = Expression.Property(target, property);
                }
                else if (owner.GetField(member, BindingFlags.Public | BindingFlags.Instance) is FieldInfo field)
                {
                    value = Expression.Field(target, field);
                }
                else
                {
                    throw new MissingMemberException(owner.FullName, member);
                }
                if (!(expected ?? typeof(TResult)).IsAssignableFrom(value.Type))
                {
                    throw new InvalidOperationException($"{owner.FullName}.{member} has unexpected type {value.Type}.");
                }
                return Expression.Lambda<Func<TInstance, TResult>>(Expression.Convert(value, typeof(TResult)), instance).Compile();
            }
        }
    }
}
