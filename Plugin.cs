using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using BNG;
using EmeraldAI;
using HarmonyLib;
using MyTrueGear;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CONVRGENCE_TrueGear;

// Same plugin identity as the supplied template, without a build-time NuGet generator.
public static class MyPluginInfo
{
    public const string PLUGIN_GUID = "CONVRGENCE_TrueGear";
    public const string PLUGIN_NAME = "TrueGear mod for CONVRGENCE";
    public const string PLUGIN_VERSION = "1.0.27";
}

[BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
public class Plugin : BasePlugin
{
    private static TrueGearMod _TrueGear;

    internal static ManualLogSource Logger;
    private static ConfigEntry<bool> enabled;
    private static ConfigEntry<bool> inventoryEvents;
    private static ConfigEntry<string> bodySlotOverrides;
    private static ConfigEntry<bool> itemInputEvents;
    private static readonly Dictionary<(int, string), float> eventTimes = new();
    private static readonly Dictionary<(int, string), float> sampleTimes = new();
    private static readonly Dictionary<(int, string), object> observedStates = new();
    private static readonly Dictionary<string, float> errorTimes = new();
    private static Transform playerTransform;
    private static int activeScene = int.MinValue;
    private static float nextSceneCheck;
    private static long sequence;

    public override void Load()
    {
        Logger = base.Log;
        _TrueGear = new TrueGearMod();

        enabled = Config.Bind("EventLogging", "Enabled", true, "Enable TrueGear gameplay effects. Original observations use Debug-level logging.");
        inventoryEvents = Config.Bind("EventLogging", "Inventory", true, "Enable body and backpack storage effects with physical slot locations.");
        bodySlotOverrides = Config.Bind("BodySlots", "LocationOverrides", "", "Optional physical location overrides: slot hierarchy suffix=Chest;another suffix=LeftHip. Semicolon separated.");
        itemInputEvents = Config.Bind("EventLogging", "ItemInputs", true, "Keep held-item controller inputs at Debug level. Named events come from actual item interactions.");

        Harmony.CreateAndPatchAll(typeof(Plugin), MyPluginInfo.PLUGIN_GUID);

        Logger.LogInfo($"Plugin {MyPluginInfo.PLUGIN_GUID} v{MyPluginInfo.PLUGIN_VERSION} loaded. TrueGear playback enabled.");
        Logger.LogInfo("[Guide] Played effect names and direction angles use Info logging. Original method observations and baselines are available at Debug log level.");
    }

    private static void Safe(string hook, Action action)
    {
        if (enabled == null || !enabled.Value) return;
        try { action(); }
        catch (Exception ex)
        {
            float now = Time.realtimeSinceStartup;
            if (!errorTimes.TryGetValue(hook, out float previous) || now - previous >= 15f)
            {
                errorTimes[hook] = now;
                Logger.LogWarning($"[ProbeError] {hook}: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static void CheckScene()
    {
        float now = Time.realtimeSinceStartup;
        if (now < nextSceneCheck) return;
        nextSceneCheck = now + 1f;
        var scene = SceneManager.GetActiveScene();
        if (scene.handle == activeScene) return;
        activeScene = scene.handle;
        eventTimes.Clear();
        sampleTimes.Clear();
        observedStates.Clear();
        GrabOwnership.Clear();
        RecentItemHands.Clear();
        ItemInputFrames.Clear();
        ItemInputLatches.Clear();
        WorldButtonStates.Clear();
        WorldButtonContactColliders.Clear();
        MeleeImpactPhysicsSteps.Clear();
        GrenadeFuseStarted.Clear();
        LandMineExplosionsLogged.Clear();
        ReloadMagazines.Clear();
        ReloadStartingMagazines.Clear();
        ReloadChamberEvents.Clear();
        AmmoCountWatches.Clear();
        AmmoStartingSources.Clear();
        BodySlotCache.Clear();
        bodyInventory = null;
        bodyHolsters = null;
        nextBodyLookup = 0f;
        DamageHp.Clear();
        DeathFactoryLogged.Clear();
        HeartbeatAudioStates.Clear();
        BandageSessions.Clear();
        currentBandageEndScope = null;
        currentDamageScope = null;
        currentFoodEatScope = null;
        currentDrinkScope = null;
        playerTransform = null;
        Logger.LogInfo($"[Scene] {scene.name} ({scene.handle}); event baselines reset.");
    }

    private static bool Emit(string eventName, Component source, string details = "", float minInterval = 0f, string sourceLabel = null)
    {
        CheckScene();
        int id = source == null ? 0 : source.GetInstanceID();
        var key = (id, eventName);
        float now = Time.realtimeSinceStartup;
        if (minInterval > 0f && eventTimes.TryGetValue(key, out float previous) && now - previous < minInterval) return false;
        if (eventTimes.Count > 8192) eventTimes.Clear();
        eventTimes[key] = now;
        Logger.LogDebug($"[Observation #{++sequence} t={Float(now)}] {eventName} | source={sourceLabel ?? ObjectName(source)}#{id} | {details}");

        return true;
    }

    private static bool Sample(Component source, string channel, float seconds = .25f)
    {
        CheckScene();
        if (source == null) return false;
        if (source is EmeraldAI.PlayerBase player)
            playerTransform = player.CentralEyeCamera != null ? player.CentralEyeCamera.transform : player.transform;
        var key = (source.GetInstanceID(), channel);
        float now = Time.realtimeSinceStartup;
        if (sampleTimes.TryGetValue(key, out float previous) && now - previous < seconds) return false;
        if (sampleTimes.Count > 8192) sampleTimes.Clear();
        sampleTimes[key] = now;
        return true;
    }

    private static void Observe(Component source, string stateName, object value)
    {
        var key = (source.GetInstanceID(), stateName);
        string context = source is RaycastWeapon weapon ? "; " + WeaponContext(weapon) : "";
        if (observedStates.Count > 8192) observedStates.Clear();
        if (!observedStates.TryGetValue(key, out var previous))
        {
            observedStates[key] = value;
            Emit("StateBaseline." + stateName, source, $"value={value}" + context);
        }
        else if (!Equals(previous, value))
        {
            observedStates[key] = value;
            if (Emit("StateChanged." + stateName, source, $"from={previous}; to={value}" + context))
            {
                if (previous is bool before && value is bool active && before != active)
                {
                    switch (stateName)
                    {
                        case "Player.GasMask.IsOn": _TrueGear.Play(active ? "GasMaskPutOn" : "GasMaskTakeOff"); break;
                        case "GasMask.FilterGood": if (!active) _TrueGear.Play("GasMaskFilterDepleted"); break;
                        case "GasMask.GlassGood": if (!active) _TrueGear.Play("GasMaskGlassBroken"); break;
                        case "EnergyRifle.ChargingFlagObserved":
                            foreach (string hand in EventHands(source)) _TrueGear.Play(hand + (active ? "EnergyRifleChargeStart" : "EnergyRifleChargeStop"));
                            break;
                        case "Flamethrower.ParticlesPlayingObserved":
                            foreach (string hand in EventHands(source)) _TrueGear.Play(hand + (active ? "FlamethrowerFireStart" : "FlamethrowerFireStop"));
                            break;
                    }
                }
                else if (stateName == "Player.Bleeding.Tick" && previous is int oldTick && value is int newTick)
                {
                    if (newTick > oldTick) _TrueGear.Play("BleedingTick");
                }
                else if (stateName == "GasMask.CrackLevel" && previous is int oldLevel && value is int newLevel)
                {
                    // One hit can cross several thresholds. Fully broken glass already
                    // has its own feedback, so only intact-glass cracks need this event.
                    if (newLevel > oldLevel && source is GasMask mask && mask.GlassGood)
                        _TrueGear.Play("GasMaskCrack");
                }
            }
        }
    }

    private static string Float(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private static string ObjectName(UnityEngine.Object value) => value == null ? "null" : value.name.Replace('\r', ' ').Replace('\n', ' ');
    private static string Position(Vector3 value) => $"({Float(value.x)},{Float(value.y)},{Float(value.z)})";

    private static string HandOf(BNG.Grabbable grab)
    {
        if (grab == null || !grab.BeingHeld) return "None";
        var holder = grab.GetPrimaryGrabber();
        return holder == null ? "Unknown" : holder.HandSide.ToString();
    }

    private static string DistanceToPlayer(Component source)
    {
        if (source == null) return "unknown";
        if (playerTransform == null)
        {
            var camera = Camera.main;
            if (camera != null) playerTransform = camera.transform;
        }
        return playerTransform == null ? "unknown" : Float(Vector3.Distance(source.transform.position, playerTransform.position));
    }

    // 事件名称仍在各个 Emit 后直接指定；双手在现场分别输出左、右手，未知手不输出。
    private static IEnumerable<string> EventHands(Component source) => EventHands(ItemHand(source));
    private static IEnumerable<string> EventHands(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) yield break;
        string hand = value.Trim();
        int recent = hand.IndexOf('(');
        if (recent >= 0) hand = hand[..recent].Trim();
        switch (hand.ToLowerInvariant())
        {
            case "left": case "lefthand": case "hand.left":
                yield return "LeftHand";
                break;
            case "right": case "righthand": case "hand.right":
                yield return "RightHand";
                break;
            case "left+right": case "right+left": case "both": case "bothhands": case "lefthand+righthand":
                yield return "LeftHand";
                yield return "RightHand";
                break;
        }
    }

    private static string EventWeaponType(string value) => value switch
    {
        "Pistol" or "Rifle" or "SMG" or "Shotgun" or "Sniper" or "LMG" or "EnergyRifle" or "Crossbow" or "Flamethrower" => value,
        _ => "UnknownWeapon"
    };

    #region Player events

    // Damage directions are SOURCE bearings, relative to CentralEyeCamera:
    // forward = 0, left = 90, back = 180, right = 270.
    private sealed class DamageScope
    {
        internal DamageScope Parent;
        internal PlayerBase Target;
        internal int TargetId;
        internal Vector3 SourcePosition;
        internal bool HasPosition;
        internal string SourceName;
        internal string Kind;
        internal bool Active = true;
    }

    [ThreadStatic] private static DamageScope currentDamageScope;
    private static readonly Dictionary<int, float> DamageHp = new();
    private static readonly HashSet<int> DeathFactoryLogged = new();

    private static bool DamageFiniteVector(Vector3 value) =>
        float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z);

    // Independent of Unity angle/Euler helpers, and safe for pitched cameras.
    // offset must point FROM the camera TO the attacker/explosion, not in the
    // projectile's direction of travel. A vertical-only offset has no bearing.
    private static bool TryCameraDamageAngle(Vector3 forward, Vector3 offset, out float angle)
    {
        angle = float.NaN;
        if (!DamageFiniteVector(forward) || !DamageFiniteVector(offset)) return false;
        double fx = forward.x, fz = forward.z, ox = offset.x, oz = offset.z;
        double forwardLength = fx * fx + fz * fz;
        double offsetLength = ox * ox + oz * oz;
        if (forwardLength < 1e-10 || offsetLength < 1e-10) return false;
        double degrees = Math.Atan2(fx * oz - fz * ox, fx * ox + fz * oz) * (180.0 / Math.PI);
        if (!double.IsFinite(degrees)) return false;
        if (degrees < 0.0) degrees += 360.0;
        angle = (float)degrees;
        if (angle >= 360f) angle = 0f;
        return true;
    }

    private static PlayerBase DamagePlayerAt(Transform target)
    {
        if (target == null) return null;
        var direct = target.GetComponentInParent<PlayerBase>();
        if (direct != null) return direct;
        var health = target.GetComponentInParent<EmeraldAI.Example.EmeraldAIPlayerHealth>();
        return health != null ? health.PlayerBase : null;
    }

    private static DamageScope DamageEnterScope(PlayerBase target, string kind,
        string sourceName, Vector3 position, bool hasPosition)
    {
        // Flush previous unobserved changes before this source becomes active.
        if (target != null) DamageObserveHp(target, "Before." + kind);
        var scope = new DamageScope
        {
            Parent = currentDamageScope,
            Target = target,
            TargetId = target == null ? 0 : target.GetInstanceID(),
            Kind = kind,
            SourceName = sourceName,
            SourcePosition = position,
            HasPosition = hasPosition && DamageFiniteVector(position)
        };
        currentDamageScope = scope;
        return scope;
    }

    private static void DamageLeaveScope(DamageScope scope)
    {
        if (scope == null || !scope.Active) return;
        scope.Active = false;
        if (ReferenceEquals(currentDamageScope, scope)) currentDamageScope = scope.Parent;
    }

    private static void DamageCompleteScope(DamageScope scope, string hook)
    {
        try
        {
            if (scope?.Target != null)
                Safe(hook, () => DamageObserveHp(scope.Target, hook));
        }
        finally { DamageLeaveScope(scope); }
    }

    // false means a confirmed non-directional cause. null means the cause is
    // not known, which must remain distinct from non-directional damage.
    private static bool? DamageKindIsDirectional(string kind) => kind switch
    {
        "Fire" or "RadiationArea" or "ExtremeRadiationArea" or "FallDamage" or
            "Bleeding" or "Drowning" or "Suffocation" => false,
        "EnemyAttack" or "EnemyProjectile" or "Explosion" => true,
        _ => null
    };

    private static void DamageObserveHp(PlayerBase player, string detection)
    {
        CheckScene();
        if (player == null) return;
        int id = player.GetInstanceID();
        float current = player.HP;
        if (!float.IsFinite(current)) { DamageHp.Remove(id); return; }
        if (current > 0f) DeathFactoryLogged.Remove(id);
        bool hadPrevious = DamageHp.TryGetValue(id, out float previous);
        if (DamageHp.Count >= 64 && !hadPrevious) DamageHp.Clear();
        // Always advance the baseline, including healing. No time debounce:
        // two independent attacks in a single frame must both be reported.
        DamageHp[id] = current;
        if (!hadPrevious || current >= previous) return;

        DamageScope scope = currentDamageScope;
        if (scope != null && (!scope.Active || (scope.TargetId != 0 && scope.TargetId != id))) scope = null;
        bool? directional = DamageKindIsDirectional(scope?.Kind);
        string angle = "unknown", sourcePosition = "unknown", cameraPosition = "unknown";
        float? directionAngle = null;
        string directionSource = "unknown";
        if (directional != false && scope != null && scope.HasPosition && player.CentralEyeCamera != null)
        {
            Transform camera = player.CentralEyeCamera.transform;
            Vector3 origin = camera.position;
            sourcePosition = Position(scope.SourcePosition);
            cameraPosition = Position(origin);
            if (DamageFiniteVector(origin) && TryCameraDamageAngle(camera.forward, scope.SourcePosition - origin, out float bearing))
            {
                angle = Float(bearing);
                directionAngle = bearing;
                directionSource = "CentralEyeCamera.ToDamageSource";
            }
        }
        string directionDetails = directional == false ? "directional=false; " :
            $"directional={(directional == true ? "true" : "unknown")}; directionAngle={angle}; " +
            $"directionSource={directionSource}; directionConvention=Front0.Left90.Back180.Right270; " +
            $"damageSourcePosition={sourcePosition}; cameraPosition={cameraPosition}; ";
        if (Emit("Player.DamageTaken", player,
            $"damage={Float(previous - current)}; hpBefore={Float(previous)}; hpAfter={Float(current)}; " +
            directionDetails +
            $"damageKind={scope?.Kind ?? "Unknown"}; damageSource={scope?.SourceName ?? "unknown"}; " +
            $"detectedBy={detection}"))
        {
            switch (scope?.Kind)
            {
                case "Fire": _TrueGear.Play("FireDamage"); break;
                case "RadiationArea":
                case "ExtremeRadiationArea": _TrueGear.Play("RadiationDamage"); break;
                case "FallDamage": _TrueGear.Play("FallDamage"); break;
                case "Bleeding": _TrueGear.Play("BleedingDamage"); break;
                case "Drowning": _TrueGear.Play("DrowningDamage"); break;
                case "Suffocation": _TrueGear.Play("SuffocationDamage"); break;
                case "EnemyAttack":
                case "EnemyProjectile":
                case "Explosion":
                    if (directionAngle.HasValue) _TrueGear.PlayAngle("DirectionalDamage", directionAngle.Value, 0f);
                    else _TrueGear.Play("DirectionalDamage");
                    break;
                default:
                    if (directionAngle.HasValue) _TrueGear.PlayAngle("PlayerDamage", directionAngle.Value, 0f);
                    else _TrueGear.Play("PlayerDamage");
                    break;
            }
        }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(EmeraldAISystem), "SendEmeraldDamage")]
    private static void EmeraldAISystem_SendEmeraldDamage_Direction_Prefix(EmeraldAISystem __instance, out DamageScope __state)
    {
        DamageScope state = null;
        Safe("EmeraldAISystem.SendEmeraldDamage.Direction", () =>
        {
            var target = DamagePlayerAt(__instance.CurrentTarget);
            state = DamageEnterScope(target, "EnemyAttack", ObjectName(__instance), __instance.transform.position, true);
        });
        __state = state;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(EmeraldAISystem), "SendEmeraldDamage")]
    private static void EmeraldAISystem_SendEmeraldDamage_Direction_Postfix(DamageScope __state) =>
        DamageCompleteScope(__state, "EmeraldAISystem.SendEmeraldDamage.After");

    [HarmonyFinalizer, HarmonyPatch(typeof(EmeraldAISystem), "SendEmeraldDamage")]
    private static Exception EmeraldAISystem_SendEmeraldDamage_Direction_Finalizer(Exception __exception, DamageScope __state)
    {
        DamageLeaveScope(__state);
        return __exception;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(EmeraldAI.Utility.EmeraldAIProjectile), "DamagePlayer", new[] { typeof(int) })]
    private static void EmeraldAIProjectile_DamagePlayer_Direction_Prefix(EmeraldAI.Utility.EmeraldAIProjectile __instance, out DamageScope __state)
    {
        DamageScope state = null;
        Safe("EmeraldAIProjectile.DamagePlayer.Direction", () =>
        {
            var attacker = __instance.EmeraldSystem;
            var target = DamagePlayerAt(__instance.StartingTarget);
            state = DamageEnterScope(target, "EnemyProjectile", attacker != null ? ObjectName(attacker) : "unknown",
                attacker != null ? attacker.transform.position : default, attacker != null);
        });
        __state = state;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(EmeraldAI.Utility.EmeraldAIProjectile), "DamagePlayer", new[] { typeof(int) })]
    private static void EmeraldAIProjectile_DamagePlayer_Direction_Postfix(DamageScope __state) =>
        DamageCompleteScope(__state, "EmeraldAIProjectile.DamagePlayer.After");

    [HarmonyFinalizer, HarmonyPatch(typeof(EmeraldAI.Utility.EmeraldAIProjectile), "DamagePlayer", new[] { typeof(int) })]
    private static Exception EmeraldAIProjectile_DamagePlayer_Direction_Finalizer(Exception __exception, DamageScope __state)
    {
        DamageLeaveScope(__state);
        return __exception;
    }

    private static DamageScope DamageEnterTrigger(PlayerBase player, Collider other)
    {
        string tag = other != null ? other.gameObject.tag : "unknown";
        // DamageDealer and KamikadzeBoom are explosion areas. Fire and
        // radiation damage are deliberately non-directional.
        bool directional = other != null && (tag == "DamageDealer" || tag == "KamikadzeBoom");
        string kind = tag == "DamageDealer" || tag == "KamikadzeBoom" ? "Explosion" : tag;
        return DamageEnterScope(player, kind, ObjectName(other),
            directional ? other.bounds.center : default, directional);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(PlayerBase), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static void PlayerBase_OnTriggerEnter_Direction_Prefix(PlayerBase __instance, Collider __0, out DamageScope __state)
    {
        DamageScope state = null;
        Safe("PlayerBase.OnTriggerEnter.Direction", () => state = DamageEnterTrigger(__instance, __0));
        __state = state;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static void PlayerBase_OnTriggerEnter_Direction_Postfix(DamageScope __state) =>
        DamageCompleteScope(__state, "PlayerBase.OnTriggerEnter.After");

    [HarmonyFinalizer, HarmonyPatch(typeof(PlayerBase), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static Exception PlayerBase_OnTriggerEnter_Direction_Finalizer(Exception __exception, DamageScope __state)
    {
        DamageLeaveScope(__state);
        return __exception;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(PlayerBase), "OnTriggerStay", new[] { typeof(Collider) })]
    private static void PlayerBase_OnTriggerStay_Direction_Prefix(PlayerBase __instance, Collider __0, out DamageScope __state)
    {
        DamageScope state = null;
        Safe("PlayerBase.OnTriggerStay.Direction", () => state = DamageEnterTrigger(__instance, __0));
        __state = state;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "OnTriggerStay", new[] { typeof(Collider) })]
    private static void PlayerBase_OnTriggerStay_Direction_Postfix(DamageScope __state) =>
        DamageCompleteScope(__state, "PlayerBase.OnTriggerStay.After");

    [HarmonyFinalizer, HarmonyPatch(typeof(PlayerBase), "OnTriggerStay", new[] { typeof(Collider) })]
    private static Exception PlayerBase_OnTriggerStay_Direction_Finalizer(Exception __exception, DamageScope __state)
    {
        DamageLeaveScope(__state);
        return __exception;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "UpdateHPBar")]
    private static void PlayerBase_UpdateHPBar_Damage_Postfix(PlayerBase __instance)
    {
        Safe("PlayerBase.UpdateHPBar.Damage", () => DamageObserveHp(__instance, "UpdateHPBar"));
    }

    [HarmonyPrefix, HarmonyPatch(typeof(PlayerBase), "Update")]
    private static void PlayerBase_Update_Damage_Prefix(PlayerBase __instance)
    {
        Safe("PlayerBase.Update.Damage.Before", () => DamageObserveHp(__instance, "Update.Before"));
    }

    // These probes only observe calls and state. They never change player values.
    private static float CapturePlayerHp(PlayerBase player, string hook)
    {
        float hp = float.NaN;
        Safe(hook, () => hp = player.HP);
        return hp;
    }

    private static string PlayerHpChange(PlayerBase player, float previousHp)
    {
        float currentHp = player.HP;
        return $"hpBefore={Float(previousHp)}, hpAfter={Float(currentHp)}, " +
               $"hpDelta={Float(currentHp - previousHp)}";
    }

    private static string TransformDetails(Transform value)
    {
        if (value == null)
            return "null";

        Vector3 position = value.position;
        return $"{value.name}@({Float(position.x)},{Float(position.y)},{Float(position.z)})";
    }

    [HarmonyPrefix, HarmonyPatch(typeof(PlayerBase), "DamageTake")]
    private static void PlayerBase_DamageTake_Prefix(PlayerBase __instance, out float __state)
    {
        Safe("PlayerBase.DamageTake.Before", () => DamageObserveHp(__instance, "DamageTake.Before"));
        __state = CapturePlayerHp(__instance, "PlayerBase.DamageTake.Prefix");
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "DamageTake")]
    private static void PlayerBase_DamageTake_Postfix(PlayerBase __instance, int DamageAmount, float __state)
    {
        Safe("PlayerBase.DamageTake.After", () => DamageObserveHp(__instance, "DamageTake.After"));
        Safe("PlayerBase.DamageTake", () =>
        {
            Emit("Player.DamageTake.Called", __instance,
                $"requestedDamage={DamageAmount}, {PlayerHpChange(__instance, __state)}");
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(PlayerBase), "DamageTakeArtifact")]
    private static void PlayerBase_DamageTakeArtifact_Prefix(PlayerBase __instance, out float __state)
    {
        Safe("PlayerBase.DamageTakeArtifact.Before", () => DamageObserveHp(__instance, "DamageTakeArtifact.Before"));
        __state = CapturePlayerHp(__instance, "PlayerBase.DamageTakeArtifact.Prefix");
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "DamageTakeArtifact")]
    private static void PlayerBase_DamageTakeArtifact_Postfix(PlayerBase __instance, int DamageAmount, float __state)
    {
        Safe("PlayerBase.DamageTakeArtifact.After", () => DamageObserveHp(__instance, "DamageTakeArtifact.After"));
        Safe("PlayerBase.DamageTakeArtifact", () =>
        {
            Emit("Player.DamageTakeArtifact.Called", __instance,
                $"requestedDamage={DamageAmount}, {PlayerHpChange(__instance, __state)}");
        });
    }

    // SendPlayerDamage and DamagePlayerStandard share RVA 0x669750 despite
    // different signatures. Observe actual damage through PlayerBase instead;
    // detouring that shared body would expose invalid extra arguments.

    [HarmonyPostfix, HarmonyPatch(typeof(EmeraldAIPlayerDamage), "StartKnockback")]
    private static void EmeraldAIPlayerDamage_StartKnockback_Postfix(EmeraldAIPlayerDamage __instance,
        Transform attacker, float force, float duration)
    {
        Safe("EmeraldAIPlayerDamage.StartKnockback", () =>
        {
            if (Emit("Player.Knockback.Called", __instance,
                $"attacker={TransformDetails(attacker)}, force={Float(force)}, duration={Float(duration)}"))
                _TrueGear.Play("Knockback");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "StartBleeding")]
    private static void PlayerBase_StartBleeding_Postfix(PlayerBase __instance)
    {
        Safe("PlayerBase.StartBleeding", () =>
        {
            Emit("Player.StartBleeding.Called", __instance,
                $"isBleeding={__instance.isBleeding}, hp={Float(__instance.HP)}, tick={__instance.bleedTickCount}");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "HealBleeding")]
    private static void PlayerBase_HealBleeding_Postfix(PlayerBase __instance)
    {
        Safe("Bandage.HealingConfirmed", () => BandageHealingConfirmed(__instance));
        Safe("PlayerBase.HealBleeding", () =>
        {
            Emit("Player.HealBleeding.Called", __instance,
                $"isBleeding={__instance.isBleeding}, hp={Float(__instance.HP)}");
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(PlayerBase), "Healing")]
    private static void PlayerBase_Healing_Prefix(PlayerBase __instance, out float __state)
    {
        __state = CapturePlayerHp(__instance, "PlayerBase.Healing.Prefix");
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "Healing")]
    private static void PlayerBase_Healing_Postfix(PlayerBase __instance, float __state)
    {
        Safe("PlayerBase.Healing", () =>
        {
            if (Emit("Player.Healing.Called", __instance, PlayerHpChange(__instance, __state)) &&
                float.IsFinite(__state) && float.IsFinite(__instance.HP) && __instance.HP > __state)
                _TrueGear.Play("PlayerHeal");
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(PlayerBase), "Healing2")]
    private static void PlayerBase_Healing2_Prefix(PlayerBase __instance, out float __state)
    {
        __state = CapturePlayerHp(__instance, "PlayerBase.Healing2.Prefix");
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "Healing2")]
    private static void PlayerBase_Healing2_Postfix(PlayerBase __instance, float __state)
    {
        Safe("PlayerBase.Healing2", () =>
        {
            if (Emit("Player.Healing2.Called", __instance, PlayerHpChange(__instance, __state)) &&
                float.IsFinite(__state) && float.IsFinite(__instance.HP) && __instance.HP > __state)
                _TrueGear.Play("PlayerHeal");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "InfirmaryHealing")]
    private static void PlayerBase_InfirmaryHealing_Postfix(PlayerBase __instance)
    {
        Safe("PlayerBase.InfirmaryHealing", () =>
        {
            Emit("Player.InfirmaryHealing.CoroutineFactoryReturned",
                __instance, $"hp={Float(__instance.HP)}, inProcess={__instance.InfirmaryHealingInProcess}; " +
                "iterator returned, execution and healing are not confirmed");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "AdrenalineShot")]
    private static void PlayerBase_AdrenalineShot_Postfix(PlayerBase __instance)
    {
        Safe("PlayerBase.AdrenalineShot", () =>
        {
            if (Emit("Player.AdrenalineShot.Called", __instance,
                $"activeFlag={__instance.Adrenaline}, hp={Float(__instance.HP)}; call alone does not prove effect success"))
                _TrueGear.Play("AdrenalineShotCalled");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "HemostatShot")]
    private static void PlayerBase_HemostatShot_Postfix(PlayerBase __instance)
    {
        Safe("PlayerBase.HemostatShot", () =>
        {
            if (Emit("Player.HemostatShot.Called", __instance,
                $"activeFlag={__instance.Hemostat}, isBleeding={__instance.isBleeding}; call alone does not prove effect success"))
                _TrueGear.Play("HemostatShotCalled");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "RegenazolShot")]
    private static void PlayerBase_RegenazolShot_Postfix(PlayerBase __instance)
    {
        Safe("PlayerBase.RegenazolShot", () =>
        {
            if (Emit("Player.RegenazolShot.Called", __instance,
                $"activeFlag={__instance.Regenazol}, hp={Float(__instance.HP)}; call alone does not prove effect success"))
                _TrueGear.Play("RegenazolShotCalled");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "AppetolShot")]
    private static void PlayerBase_AppetolShot_Postfix(PlayerBase __instance)
    {
        Safe("PlayerBase.AppetolShot", () =>
        {
            if (Emit("Player.AppetolShot.Called", __instance,
                $"activeFlag={__instance.Appetol}; call alone does not prove effect success"))
                _TrueGear.Play("AppetolShotCalled");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "AntiradiationBuff")]
    private static void PlayerBase_AntiradiationBuff_Postfix(PlayerBase __instance)
    {
        Safe("PlayerBase.AntiradiationBuff", () =>
        {
            if (Emit("Player.AntiradiationBuff.Called", __instance,
                $"activeFlag={__instance.Antirad}; call alone does not prove effect success"))
                _TrueGear.Play("AntiradiationBuffCalled");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "PlayDrowningSound")]
    private static void PlayerBase_PlayDrowningSound_Postfix(PlayerBase __instance)
    {
        Safe("PlayerBase.PlayDrowningSound", () =>
        {
            if (Emit("Player.DrowningSound.Called", __instance,
                $"hp={Float(__instance.HP)}; audio cue, not confirmation of drowning damage", 0.2f))
                _TrueGear.Play("DrowningSound");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "GasMaskPutOn")]
    private static void PlayerBase_GasMaskPutOn_Postfix(PlayerBase __instance)
    {
        Safe("PlayerBase.GasMaskPutOn", () =>
        {
            Emit("Player.GasMaskPutOn.Called", __instance,
                $"isOn={__instance.GasMaskIsOn}, isOk={__instance.GasMaskIsOk}");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "GasMaskTakeOff")]
    private static void PlayerBase_GasMaskTakeOff_Postfix(PlayerBase __instance)
    {
        Safe("PlayerBase.GasMaskTakeOff", () =>
        {
            Emit("Player.GasMaskTakeOff.Called", __instance,
                $"isOn={__instance.GasMaskIsOn}, isOk={__instance.GasMaskIsOk}");
        });
    }

    private static void DeathFactoryReturned(PlayerBase player, string eventName)
    {
        CheckScene();
        if (player == null || !DeathFactoryLogged.Add(player.GetInstanceID())) return;
        if (Emit(eventName, player,
            $"hp={Float(player.HP)}; iterator returned, death transition execution is not confirmed"))
            _TrueGear.Play("PlayerDeath");
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "DeathLoadToHideout")]
    private static void PlayerBase_DeathLoadToHideout_Postfix(PlayerBase __instance)
    {
        Safe("PlayerBase.DeathLoadToHideout", () => DeathFactoryReturned(__instance,
            "Player.DeathLoadToHideout.CoroutineFactoryReturned"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "DeathHideoutRestart")]
    private static void PlayerBase_DeathHideoutRestart_Postfix(PlayerBase __instance)
    {
        Safe("PlayerBase.DeathHideoutRestart", () => DeathFactoryReturned(__instance,
            "Player.DeathHideoutRestart.CoroutineFactoryReturned"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "LastChanceIE")]
    private static void PlayerBase_LastChanceIE_Postfix(PlayerBase __instance)
    {
        Safe("PlayerBase.LastChanceIE", () =>
        {
            Emit("Player.LastChance.CoroutineFactoryReturned", __instance,
                $"hp={Float(__instance.HP)}, activeFlag={__instance.LastChance}; iterator returned, execution is not confirmed");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "Update")]
    private static void PlayerBase_Update_PlayerState_Postfix(PlayerBase __instance)
    {
        HeartbeatUpdate(__instance);
        Safe("PlayerBase.Update.PlayerState", () =>
        {
            DamageObserveHp(__instance, "Update.After");
            if (!Sample(__instance, "Player.State", 0.25f))
                return;

            Observe(__instance, "Player.Bleeding.Tick", __instance.bleedTickCount);
            Observe(__instance, "Player.GasMask.IsOn", __instance.GasMaskIsOn);
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(GasMask), "Update")]
    private static void GasMask_Update_MaskState_Postfix(GasMask __instance)
    {
        Safe("GasMask.Update.MaskState", () =>
        {
            if (!Sample(__instance, "GasMask.State", 0.25f))
                return;

            Observe(__instance, "GasMask.FilterGood", __instance.FilterGood);
            Observe(__instance, "GasMask.GlassGood", __instance.GlassGood);
            int crackLevel = __instance.Crack3 ? 3 : __instance.Crack2 ? 2 : __instance.Crack1 ? 1 : 0;
            Observe(__instance, "GasMask.CrackLevel", crackLevel);
        });
    }

    #endregion

    #region Audio-synchronized low-health heartbeat

    private sealed class HeartbeatAudioState
    {
        internal int RootId;
        internal int Scene;
        internal AudioSource Source;
        internal AudioClip Clip;
        internal int[] Markers;
        internal int PreviousSample = -1;
        internal float PreviousRealtime;
        internal float NextLookup;
        internal bool Active;
        internal long Pulse;
    }

    private static readonly Dictionary<int, HeartbeatAudioState> HeartbeatAudioStates = new();

    // Measured strong-pulse onsets from sharedassets1.assets/HeartBeat: a looping
    // 44.1 kHz stereo clip with 1,423,777 sample frames, 32 Lub/Dub pairs.
    // The table is used only for this clip descriptor, never as a guessed BPM timer.
    private const double HeartbeatClipSeconds = 1423777d / 44100d;
    private static readonly int[] HeartbeatReferenceMarkers =
    {
        6578, 21186, 49478, 63514, 94138, 108790, 139942, 154550,
        182842, 196834, 227502, 242154, 273306, 287914, 316250, 330198,
        360910, 375562, 406714, 421322, 449614, 463606, 494274, 508926,
        540078, 554686, 582978, 596970, 627682, 642290, 673486, 688050,
        716254, 730378, 761046, 775698, 806850, 821458, 849750, 863742,
        894410, 909062, 940214, 954822, 983114, 997106, 1027774, 1042470,
        1073622, 1088186, 1116522, 1130514, 1161182, 1175834, 1206986, 1221594,
        1249886, 1263878, 1294546, 1309198, 1340350, 1354958, 1383294, 1397286
    };
    private static readonly double[] HeartbeatMarkerSeconds =
        Array.ConvertAll(HeartbeatReferenceMarkers, sample => sample / 44100d);

    private static bool HeartbeatIsKnownClip(AudioClip clip)
    {
        return clip != null && string.Equals(clip.name, "HeartBeat", StringComparison.OrdinalIgnoreCase)
            && clip.frequency == 44100 && clip.channels == 2
            && Math.Abs(clip.samples - 1423777) <= 1;
    }

    private static int[] HeartbeatClipMarkers(AudioClip clip)
    {
        var markers = new int[HeartbeatMarkerSeconds.Length];
        for (int index = 0; index < markers.Length; index++)
            markers[index] = Math.Min(clip.samples - 1, (int)Math.Round(HeartbeatMarkerSeconds[index] * clip.frequency));
        return markers;
    }

    // At most the latest recent marker is returned: a stalled frame or manual seek
    // must never cause a burst of old heartbeat effects.
    private static int HeartbeatLatestMarker(int previous, int current, int samples,
        bool loop, int[] markers, int maxAdvance, int maxLateness, out int lateness)
    {
        lateness = 0;
        if (samples <= 0 || current < 0 || current >= samples || markers == null || markers.Length == 0)
            return -1;

        int end = current;
        int start = previous;
        if (start < 0)
            return -1; // Establish a baseline; do not replay a pulse after pause/unmute.
        else if (current < previous)
        {
            int advance = samples - previous + current;
            if (loop && advance <= maxAdvance)
                end += samples;
            else
                return -1;
        }
        else if (current - previous > maxAdvance)
            return -1;

        int latest = -1;
        int latestPosition = -1;
        for (int index = 0; index < markers.Length; index++)
        {
            int position = markers[index];
            if (position > start && position <= end && position > latestPosition)
            {
                latest = index;
                latestPosition = position;
            }
            position += samples;
            if (position > start && position <= end && position > latestPosition)
            {
                latest = index;
                latestPosition = position;
            }
        }
        if (latest < 0 || end - latestPosition > maxLateness) return -1;
        lateness = end - latestPosition;
        return latest;
    }

    private static void HeartbeatStop(PlayerBase player, HeartbeatAudioState state, string reason)
    {
        state.Active = false;
        state.PreviousSample = -1;
    }

    // Call on every PlayerBase.Update, outside the quarter-second Player.State sampler.
    // This is a helper called from the existing method-level Harmony patch; no global
    // AudioSource hook or additional native target is needed.
    private static void HeartbeatUpdate(PlayerBase player)
    {
        if (enabled == null || !enabled.Value)
        {
            HeartbeatAudioStates.Clear();
            return;
        }
        Safe("PlayerBase.Update.Heartbeat", () =>
        {
            CheckScene();
            if (player == null) return;
            int playerId = player.GetInstanceID();
            int scene = player.gameObject.scene.handle;
            if (!HeartbeatAudioStates.TryGetValue(playerId, out var state))
            {
                if (HeartbeatAudioStates.Count >= 8) HeartbeatAudioStates.Clear();
                state = new HeartbeatAudioState { Scene = scene };
                HeartbeatAudioStates[playerId] = state;
            }
            var root = player.NearDeadEffect;
            if (root == null || !root.activeInHierarchy || !(player.HP > 0f)
                || !player.enabled || !player.gameObject.activeInHierarchy)
            {
                HeartbeatStop(player, state, player.HP <= 0f ? "dead" : "effectInactive");
                return;
            }
            float now = Time.realtimeSinceStartup;
            int rootId = root.GetInstanceID();
            if (state.Scene != scene || state.RootId != rootId)
            {
                HeartbeatStop(player, state, "sourceChanged");
                state.Scene = scene;
                state.RootId = rootId;
                state.Source = null;
                state.Clip = null;
                state.NextLookup = 0f;
            }
            if (state.Source == null && now >= state.NextLookup)
            {
                state.NextLookup = now + .5f;
                foreach (var candidate in root.GetComponentsInChildren<AudioSource>(true))
                {
                    if (candidate != null && HeartbeatIsKnownClip(candidate.clip))
                    {
                        state.Source = candidate;
                        break;
                    }
                }
            }
            var source = state.Source;
            if (source == null || !source.enabled || !source.gameObject.activeInHierarchy
                || !source.isPlaying || source.mute || !(source.volume > 0f)
                || (AudioListener.pause && !source.ignoreListenerPause)
                || (!(AudioListener.volume > 0f) && !source.ignoreListenerVolume))
            {
                HeartbeatStop(player, state, "audioStoppedOrMuted");
                return;
            }
            var clip = source.clip;
            if (!HeartbeatIsKnownClip(clip) || !(source.pitch > 0f))
            {
                HeartbeatStop(player, state, "clipChanged");
                state.Source = null;
                state.Clip = null;
                state.NextLookup = 0f;
                return;
            }
            if (state.Clip == null || state.Clip.GetInstanceID() != clip.GetInstanceID())
            {
                state.Clip = clip;
                state.Markers = HeartbeatClipMarkers(clip);
                state.PreviousSample = -1;
            }
            int current = source.timeSamples;
            int frequency = clip.frequency;
            state.Active = true;
            float elapsed = now - state.PreviousRealtime;
            int previous = elapsed >= 0f && elapsed <= .5f ? state.PreviousSample : -1;
            // Allow the normal sample cursor granularity, but do not replay old beats
            // after a long frame. Cursor position, rather than wall-clock BPM, drives it.
            int maxAdvance = (int)(frequency * (Math.Max(0f, Math.Min(elapsed, .5f)) * source.pitch + .12f));
            int maxLateness = (int)(frequency * .10f * Math.Max(1f, source.pitch));
            int marker = HeartbeatLatestMarker(previous, current, clip.samples, source.loop,
                state.Markers, maxAdvance, maxLateness, out int lateSamples);
            state.PreviousSample = current;
            state.PreviousRealtime = now;
            if (marker >= 0)
            {
                if (Emit("Player.Heartbeat", player,
                    $"pulse={++state.Pulse}; beatInClip={marker / 2 + 1}; phase={(marker % 2 == 0 ? "Lub" : "Dub")}; clip={ObjectName(clip)}; marker={marker + 1}; "
                    + $"audioTime={Float((float)current / frequency)}; markerTime={Float((float)state.Markers[marker] / frequency)}; "
                    + $"observedDelayMs={Float((float)lateSamples / frequency / source.pitch * 1000f)}; hp={Float(player.HP)}; sync=AudioSource.timeSamples"))
                    _TrueGear.Play(marker % 2 == 0 ? "HeartbeatLub" : "HeartbeatDub");
            }
        });
    }

    #endregion

    #region Weapon events

    private static readonly Dictionary<(int Scene, int Instance), (string Hand, float Time)> ManualSlideBackContexts = new();
    private const int ManualSlideContextLimit = 256;
    private const float ManualSlideReturnSeconds = 2f;

    private static Grabbable WeaponGrab(RaycastWeapon weapon)
    {
        if (weapon == null) return null;
        if (weapon.mainGrab != null && weapon.mainGrab.BeingHeld) return weapon.mainGrab;
        return weapon.grab != null ? weapon.grab : weapon.mainGrab;
    }

    private static bool PlayerHoldsWeapon(RaycastWeapon weapon)
    {
        Grabbable grab = WeaponGrab(weapon);
        return grab != null && grab.BeingHeld;
    }

    private sealed class WeaponGripSnapshot
    {
        public bool Held;
        public int Primary;
        public int ObservedHands;
        public bool PistolSupport;
        public bool GrabbableTwoHands;
        public string Evidence = "None";
        public bool TwoHanded => Held && (ObservedHands == 3 || PistolSupport || GrabbableTwoHands);
    }

    private static int WeaponHandMask(Grabber holder)
    {
        if (holder == null) return 0;
        return holder.HandSide == ControllerHand.Left ? 1 : holder.HandSide == ControllerHand.Right ? 2 : 0;
    }

    private static string WeaponHandName(int mask) => mask == 1 ? "Left" : mask == 2 ? "Right" : mask == 3 ? "Left+Right" : "Unknown";

    private static int WeaponObservedGrabHands(Grabbable grab)
    {
        if (grab == null || !grab.BeingHeld) return 0;
        int hands = 0;
        var holders = grab.HeldByGrabbers;
        if (holders != null)
            for (int i = 0; i < holders.Count && i < 8; i++) hands |= WeaponHandMask(holders[i]);
        return hands | WeaponHandMask(grab.GetPrimaryGrabber());
    }

    private static void WeaponCollectHands(Grabbable grab, string source, WeaponGripSnapshot snapshot, List<string> evidence)
    {
        int hands = WeaponObservedGrabHands(grab);
        if (hands == 0) return;
        snapshot.ObservedHands |= hands;
        evidence.Add(source + ":" + WeaponHandName(hands));
    }

    private static WeaponGripSnapshot WeaponReadGrip(RaycastWeapon weapon)
    {
        var snapshot = new WeaponGripSnapshot();
        if (weapon == null) return snapshot;
        Grabbable primary = WeaponGrab(weapon);
        snapshot.Held = primary != null && primary.BeingHeld;
        snapshot.Primary = snapshot.Held ? WeaponHandMask(primary.GetPrimaryGrabber()) : 0;
        if (snapshot.Held && snapshot.Primary == 0) snapshot.Primary = WeaponHandMask(weapon.thisGrabber);
        var evidence = new List<string>();
        WeaponCollectHands(primary, "MainGrab", snapshot, evidence);
        if (weapon.grab != null && weapon.grab != primary)
            WeaponCollectHands(weapon.grab, "BaseGrab", snapshot, evidence);
        WeaponCollectHands(weapon.SecondHandGrabbable, "SecondHandGrabbable", snapshot, evidence);
        if (primary != null)
            WeaponCollectHands(primary.SecondaryGrabbable, "Main.SecondaryGrabbable", snapshot, evidence);
        if (weapon.grab != null && weapon.grab != primary)
            WeaponCollectHands(weapon.grab.SecondaryGrabbable, "Base.SecondaryGrabbable", snapshot, evidence);
        snapshot.PistolSupport = weapon.PistolSecondHand;
        snapshot.GrabbableTwoHands = (primary != null && primary.BeingHeld && primary.grabbingTwoHands) ||
                                    (weapon.grab != null && weapon.grab.BeingHeld && weapon.grab.grabbingTwoHands);
        if (snapshot.PistolSupport) evidence.Add("PistolSecondHandFlag");
        if (snapshot.GrabbableTwoHands) evidence.Add("Grabbable.grabbingTwoHandsFlag");
        int mainHands = WeaponObservedGrabHands(primary) | WeaponObservedGrabHands(weapon.grab);
        if (snapshot.Held && snapshot.Primary == 0 && (mainHands == 1 || mainHands == 2))
            snapshot.Primary = mainHands;
        snapshot.Evidence = evidence.Count == 0 ? "None" : string.Join("+", evidence);
        return snapshot;
    }

    private static string WeaponGripContext(WeaponGripSnapshot grip)
    {
        bool twoHanded = grip.TwoHanded;
        int opposite = grip.Primary == 1 ? 2 : grip.Primary == 2 ? 1 : 0;
        int support = grip.ObservedHands & opposite;
        string supportSource = support != 0 ? "ObservedGrabber" : "None";
        if (support == 0 && twoHanded && opposite != 0)
        {
            // Pistol support can be a snap flag with no second Grabbable. Its hand is
            // the opposite of the observed primary hand, and is explicitly marked inferred.
            support = opposite;
            supportSource = "InferredOppositePrimaryFromTwoHandSignal";
        }
        string supportHand = support != 0 ? WeaponHandName(support) : twoHanded ? "Unknown" : "None";
        string heldHands = grip.ObservedHands == 0 ? (grip.Held ? "Unknown" : "None") : WeaponHandName(grip.ObservedHands);
        return $"primaryHand={WeaponHandName(grip.Primary)}, supportHand={supportHand}, heldHands={heldHands}, " +
               $"heldHandsMeaning=ObservedGrabbersOnly, twoHanded={twoHanded}, held={grip.Held}, " +
               $"playerActionUnconfirmed={!grip.Held}, supportHandSource={supportSource}, " +
               $"pistolSecondHand={grip.PistolSupport}, grabbingTwoHands={grip.GrabbableTwoHands}, " +
               $"gripEvidence={grip.Evidence}";
    }

    internal readonly struct WeaponModelClassification
    {
        internal readonly string Type;
        internal readonly string Model;
        internal readonly string Subtype;
        internal WeaponModelClassification(string type, string model, string subtype = "None")
        { Type = type; Model = model; Subtype = subtype; }
    }

    // Pure managed helper: only exact aliases after normalizing Unity duplicate suffixes,
    // spaces, hyphens and underscores. A magazine/holster containing a model name does not match.
    internal static WeaponModelClassification WeaponClassifyModelAlias(string value)
    {
        string token = (value ?? "").Trim();
        token = System.Text.RegularExpressions.Regex.Replace(token, @"(?:\s*\((?:Clone|\d+)\))+$", "",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        token = token.Replace("-", "").Replace("_", "").Replace(" ", "").ToUpperInvariant();
        if (token.EndsWith("NEW", System.StringComparison.Ordinal)) token = token.Substring(0, token.Length - 3);
        return token switch
        {
            "PISTOL" => new("Pistol", "Pistol"),
            "PM" => new("Pistol", "PM"),
            "PMM" => new("Pistol", "PMM"),
            "PB" => new("Pistol", "PB"),
            "TT33" => new("Pistol", "TT-33"),
            "STECHKIN" => new("Pistol", "Stechkin"),
            "REVOLVER" => new("Pistol", "Revolver", "Revolver"),
            "RSH12" => new("Pistol", "RSh-12", "Revolver"),
            "AK" => new("Rifle", "AK"),
            "AKM" => new("Rifle", "AKM"),
            "AK103" => new("Rifle", "AK-103"),
            "SKS" => new("Rifle", "SKS"),
            "GROZA" => new("Rifle", "Groza"),
            // A scoped/sniper game flag can override this conservative model fallback.
            "MOSIN" => new("Rifle", "Mosin", "BoltAction"),
            "PPSH" => new("SMG", "PPSh"),
            "PP91" => new("SMG", "PP-91"),
            "KLIN" => new("SMG", "Klin"),
            "SAIGA" => new("Shotgun", "Saiga"),
            "OBREZ" => new("Shotgun", "Obrez", "BreakAction"),
            "IZH43" => new("Shotgun", "IZH-43", "BreakAction"),
            "MTS255" => new("Shotgun", "MTs255", "RevolvingShotgun"),
            "SVD" => new("Sniper", "SVD"),
            "VSS" => new("Sniper", "VSS"),
            "PKM" => new("LMG", "PKM"),
            "ENERGYRIFLE" => new("EnergyRifle", "EnergyRifle"),
            "CROSSBOW" => new("Crossbow", "Crossbow"),
            "FLAMETHROWER" => new("Flamethrower", "Flamethrower"),
            _ => new("Unknown", "Unknown")
        };
    }

    private static T WeaponClassificationComponent<T>(RaycastWeapon weapon, Component source) where T : Component
    {
        // Do not walk arbitrary children: attachments or stored weapons can contain other components.
        if (source != null)
        {
            T value = source.GetComponent<T>();
            if (value != null) return value;
        }
        return weapon != null ? weapon.GetComponentInParent<T>() : source != null ? source.GetComponentInParent<T>() : null;
    }

    private static string WeaponClassificationLabel(string value)
        => string.IsNullOrEmpty(value) ? "Unknown" : value.Replace('\r', ' ').Replace('\n', ' ').Replace('|', '/').Replace(',', ';');

    private static string WeaponTypeContext(RaycastWeapon weapon, Component source = null, string knownType = null)
        => WeaponTypeContext(weapon, out _, source, knownType);

    private static string WeaponEventType(RaycastWeapon weapon, Component source = null, string knownType = null)
    {
        WeaponTypeContext(weapon, out string type, source, knownType);
        return EventWeaponType(type);
    }

    private static string WeaponTypeContext(RaycastWeapon weapon, out string type, Component source = null, string knownType = null)
    {
        source = source != null ? source : weapon;
        WeaponIdTag tag = WeaponClassificationComponent<WeaponIdTag>(weapon, source);
        string weaponId = tag != null ? tag.WeaponId : null;
        var idAlias = WeaponClassifyModelAlias(weaponId);
        string objectName = source != null ? source.gameObject.name : null;
        var nameAlias = WeaponClassifyModelAlias(objectName);
        if (nameAlias.Type == "Unknown" && weapon != null)
            nameAlias = WeaponClassifyModelAlias(weapon.gameObject.name);
        Revolver revolver = weapon != null && weapon.Revolver != null ? weapon.Revolver : WeaponClassificationComponent<Revolver>(weapon, source);
        Mosin mosin = weapon != null && weapon.Mosin != null ? weapon.Mosin : WeaponClassificationComponent<Mosin>(weapon, source);
        PPSh ppsh = weapon != null && weapon.PPSh != null ? weapon.PPSh : WeaponClassificationComponent<PPSh>(weapon, source);

        type = "Unknown";
        string evidence = "Unclassified", modelHint = "Unknown", subtype = "None";
        // These explicit flags/components precede generic classes. MTs255 reuses Revolver,
        // and SKS reuses Mosin, so class names alone would misclassify both weapons.
        if (!string.IsNullOrEmpty(knownType)) { type = knownType; evidence = "KnownCallbackComponent"; modelHint = knownType; }
        else if (weapon != null && weapon.IsFlamethrower) { type = "Flamethrower"; evidence = "RaycastWeapon.IsFlamethrower"; modelHint = type; }
        else if (weapon != null && (weapon.isEnergyRifle || weapon.EnergyRifle)) { type = "EnergyRifle"; evidence = "RaycastWeapon.EnergyRifleFlag"; modelHint = type; }
        else if ((weapon != null && weapon.isMts255) || (revolver != null && revolver.Mts255))
        { type = "Shotgun"; evidence = "RaycastWeapon.isMts255/Revolver.Mts255"; modelHint = "MTs255"; subtype = "RevolvingShotgun"; }
        else if (weapon != null && weapon.isPKM) { type = "LMG"; evidence = "RaycastWeapon.isPKM"; modelHint = "PKM"; }
        else if ((weapon != null && weapon.isSKS) || (mosin != null && mosin.isSKS))
        { type = "Rifle"; evidence = "RaycastWeapon.isSKS/Mosin.isSKS"; modelHint = "SKS"; }
        else if (weapon != null && weapon.isAKM) { type = "Rifle"; evidence = "RaycastWeapon.isAKM"; modelHint = "AKM"; }
        else if (weapon != null && (weapon.IsObrez || weapon.Obrez != null))
        { type = "Shotgun"; evidence = "RaycastWeapon.IsObrez/Obrez"; modelHint = "Obrez"; subtype = "BreakAction"; }
        else if (weapon != null && (weapon.IsSniper || weapon.AchievementSniper))
        { type = "Sniper"; evidence = "RaycastWeapon.IsSniper/AchievementSniper"; }
        else if (idAlias.Type != "Unknown") { type = idAlias.Type; evidence = "WeaponIdTag.ExactAlias"; subtype = idAlias.Subtype; }
        else if ((weapon != null && weapon.IsRevolver) || revolver != null)
        { type = "Pistol"; evidence = "RaycastWeapon.IsRevolver/Revolver"; modelHint = "Revolver"; subtype = "Revolver"; }
        else if (ppsh != null) { type = "SMG"; evidence = "Component.PPSh"; modelHint = "PPSh"; }
        else
        {
            // Achievement fields are per-weapon category markers, not holding-hand flags.
            var categories = new HashSet<string>();
            if (weapon != null)
            {
                if (weapon.AchievementPistol || weapon.AchievementRevolver) categories.Add("Pistol");
                if (weapon.AchievementSMG) categories.Add("SMG");
                if (weapon.AchievementShotgun) categories.Add("Shotgun");
                if (weapon.AchievementRifle) categories.Add("Rifle");
                if (weapon.AchievementSniper) categories.Add("Sniper");
                if (weapon.AchievementMachineGun) categories.Add("LMG");
            }
            if (categories.Count == 1)
            {
                foreach (string category in categories) type = category;
                evidence = "RaycastWeapon.AchievementCategory";
            }
            else if (categories.Count > 1) evidence = "ConflictingAchievementCategories";
            else if (WeaponClassificationComponent<Crossbow>(weapon, source) != null)
            { type = "Crossbow"; evidence = "Component.Crossbow"; modelHint = type; }
            else if (WeaponClassificationComponent<EnergyRifle>(weapon, source) != null)
            { type = "EnergyRifle"; evidence = "Component.EnergyRifle"; modelHint = type; }
            else if (WeaponClassificationComponent<Flamethrower>(weapon, source) != null)
            { type = "Flamethrower"; evidence = "Component.Flamethrower"; modelHint = type; }
            else if ((weapon != null && weapon.IsMosin) || mosin != null)
            { type = "Rifle"; evidence = "RaycastWeapon.IsMosin/Mosin"; modelHint = "Mosin"; subtype = "BoltAction"; }
            else
            {
                var cosmetics = WeaponClassificationComponent<TextureOnlyWeaponCosmeticsReporter>(weapon, source);
                if (cosmetics != null)
                {
                    var cosmeticAlias = WeaponClassifyModelAlias(cosmetics.WeaponType.ToString());
                    type = cosmeticAlias.Type; modelHint = cosmeticAlias.Model; subtype = cosmeticAlias.Subtype;
                    evidence = "Component.CosmeticWeaponType";
                }
                else if (WeaponClassificationComponent<Pistol>(weapon, source) != null)
                { type = "Pistol"; evidence = "Component.Pistol"; modelHint = "Pistol"; }
                else if (nameAlias.Type != "Unknown")
                { type = nameAlias.Type; evidence = "ModelName.ExactAlias"; subtype = nameAlias.Subtype; }
            }
        }

        // Preserve a canonical model when an ID/name is known, otherwise retain the raw name
        // for extending this diagnostic classifier without inventing a model from grip style.
        string model = idAlias.Type != "Unknown" ? idAlias.Model : nameAlias.Type != "Unknown" ? nameAlias.Model : modelHint;
        // Converted prefabs may retain "RevolverNEW" or "MosinNEW" names.
        if (modelHint == "MTs255" || modelHint == "SKS") model = modelHint;
        if (type == "Pistol" && ((weapon != null && weapon.IsRevolver) || revolver != null)) subtype = "Revolver";
        if (type == "Pistol" && subtype == "Revolver")
        {
            var revolverCosmetics = WeaponClassificationComponent<RevolverCosmeticsReporter>(weapon, source);
            if (revolverCosmetics != null && revolverCosmetics.isRSh12)
            { model = "RSh-12"; evidence += "+RevolverCosmeticsReporter.isRSh12"; }
        }
        if (model == "Unknown") model = WeaponClassificationLabel(objectName);
        if (subtype == "None")
        {
            if (idAlias.Type == type) subtype = idAlias.Subtype;
            else if (nameAlias.Type == type) subtype = nameAlias.Subtype;
        }
        return $"weaponType={type}, weaponModel={WeaponClassificationLabel(model)}, weaponSubtype={subtype}, " +
               $"classifySource={evidence}, weaponId={WeaponClassificationLabel(weaponId)}";
    }

    private static string WeaponContext(RaycastWeapon weapon, Component source = null, string knownType = null)
    {
        if (weapon == null) return WeaponTypeContext(null, source, knownType) + ", weapon=unresolved, primaryHand=Unknown, supportHand=Unknown, heldHands=None, twoHanded=false, held=false, playerActionUnconfirmed=true";
        return WeaponTypeContext(weapon, source, knownType) + ", " + WeaponGripContext(WeaponReadGrip(weapon)) +
               $", chambered={weapon.BulletInChamber}, jammed={weapon.IsJammed}, stock={weapon.Stock}";
    }

    // This is the recoil entry verified in the v1.0.0 game test. TwoHandsRecoil
    // aliases an unsafe native implementation in this build and must not be hooked.
    // Classify the current grip here rather than entering extra native recoil methods.
    [HarmonyPostfix, HarmonyPatch(typeof(RaycastWeapon), "ApplyRecoil")]
    private static void Weapon_ApplyRecoil_Postfix(RaycastWeapon __instance)
    {
        Safe("Weapon.ApplyRecoil", () =>
        {
            WeaponGripSnapshot grip = WeaponReadGrip(__instance);
            if (!grip.Held) return;
            string typeContext = WeaponTypeContext(__instance, out string type);
            if (Emit(grip.TwoHanded ? "Weapon.Fire.TwoHanded" : "Weapon.Fire.SingleHand", __instance,
                "observation=ApplyRecoilCallback, projectileResult=unverified, " +
                typeContext + ", " + WeaponGripContext(grip) + $", stock={__instance.Stock}"))
            {
                // Arrow launch is the single named firing source for crossbows.
                if (EventWeaponType(type) == "Crossbow") return;
                foreach (string hand in EventHands(grip.TwoHanded ? "Left+Right" : WeaponHandName(grip.Primary)))
                    _TrueGear.Play(hand + EventWeaponType(type) + "Shoot");
            }
        });
    }
    // Actual magazine seating lives on MagazineSlide, rather than relying on
    // the RaycastWeapon UnityEvent wrappers. Start suppresses load-game items.
    private sealed class ReloadMagazineState
    {
        public int ItemId;
        public Grabbable Item;
        public string Name = "None";
        public string Hand = "None";
        public string ActualHand = "None";
        public int Rounds;
        public RaycastWeapon Weapon;
    }
    private static readonly Dictionary<(int Scene, int Id), ReloadMagazineState> ReloadMagazines = new();
    private static readonly HashSet<(int Scene, int Id)> ReloadStartingMagazines = new();
    private static readonly Dictionary<(int Scene, int Id), (int Frame, bool Loaded)> ReloadChamberEvents = new();

    private sealed class ReloadMagazineEjectScope
    {
        public ReloadMagazineEjectScope Parent;
        public int Scene;
        public int SlideId;
        public int ItemId;
        public string Hand = "Unknown";
        public bool Closed;
    }

    [ThreadStatic] private static ReloadMagazineEjectScope currentMagazineEjectScope;

    private static ReloadMagazineEjectScope ReloadFindMagazineEject(int scene, int slideId, int itemId)
    {
        if (itemId == 0) return null;
        for (var scope = currentMagazineEjectScope; scope != null; scope = scope.Parent)
            if (!scope.Closed && scope.Scene == scene && scope.SlideId == slideId && scope.ItemId == itemId)
                return scope;
        return null;
    }

    private static ReloadMagazineEjectScope ReloadBeginMagazineEject(MagazineSlide slide)
    {
        ReloadMagazineEjectScope result = null;
        Safe("Reload.Magazine.Eject.Before", () =>
        {
            CheckScene();
            if (slide == null) return;
            ReloadMagazineState actual = ReloadReadMagazine(slide);
            WeaponGripSnapshot grip = WeaponReadGrip(ReloadMagazineWeapon(slide));
            result = new ReloadMagazineEjectScope
            {
                Parent = currentMagazineEjectScope,
                Scene = slide.gameObject.scene.handle, SlideId = slide.GetInstanceID(), ItemId = actual.ItemId,
                Hand = grip.Held ? WeaponHandName(grip.TwoHanded ? 3 : grip.Primary) : "Unknown"
            };
            currentMagazineEjectScope = result;
            // EjectMagazine synchronously calls detachMagazine. Seed from the
            // actual slot before it can change so a stale cached magazine does
            // not turn an empty/rejected command into a historical removal.
            ReloadObserveMagazine(slide, "EjectMagazine.before", seed: true);
        });
        return result;
    }

    private static void ReloadEndMagazineEject(ReloadMagazineEjectScope scope)
    {
        if (scope == null || scope.Closed) return;
        scope.Closed = true;
        if (ReferenceEquals(currentMagazineEjectScope, scope)) currentMagazineEjectScope = scope.Parent;
    }

    // Bits: remove old magazine = 1, insert new magazine = 2. A seeded state
    // makes first removal observable, and callback + LateUpdate emits once.
    internal static int ReloadMagazineEdges(int before, int after)
        => before == after ? 0 : (before != 0 ? 1 : 0) | (after != 0 ? 2 : 0);

    private static bool ReloadKnownHand(string hand)
        => hand != null && (hand.StartsWith("Left", StringComparison.Ordinal) || hand.StartsWith("Right", StringComparison.Ordinal));

    private static RaycastWeapon ReloadMagazineWeapon(MagazineSlide slide)
        => slide.parentWeapon != null ? slide.parentWeapon : slide.GetComponentInParent<RaycastWeapon>();

    private static ReloadMagazineState ReloadReadMagazine(MagazineSlide slide)
    {
        Grabbable item = slide.magazineInPlace ? slide.HeldMagazine : null;
        if (item == null) return new ReloadMagazineState();
        BulletsDestoyer rounds = item.GetComponent<BulletsDestoyer>();
        return new ReloadMagazineState
        {
            ItemId = item.GetInstanceID(), Item = item, Name = ObjectName(item.gameObject),
            Hand = ItemHand(item), ActualHand = ItemMaskName(ItemHeldMask(item)),
            Rounds = rounds != null ? ReadAmmoCount(rounds) : -1,
            Weapon = ReloadMagazineWeapon(slide)
        };
    }

    private static void ReloadObserveMagazine(MagazineSlide slide, string operation, bool seed = false)
    {
        Safe("Reload.Magazine." + operation, () =>
        {
            CheckScene();
            var key = (slide.gameObject.scene.handle, slide.GetInstanceID());
            ReloadMagazineState next = ReloadReadMagazine(slide);
            bool known = ReloadMagazines.TryGetValue(key, out var before);
            if (ReloadMagazines.Count >= 1024 && !known) ReloadMagazines.Clear();
            ReloadMagazines[key] = next;
            if (!known || seed || ReloadStartingMagazines.Contains(key)) return;
            int edges = ReloadMagazineEdges(before.ItemId, next.ItemId);
            if (edges == 0) return;
            RaycastWeapon weapon = ReloadMagazineWeapon(slide);
            ReloadMagazineEjectScope eject = ReloadFindMagazineEject(key.Item1, key.Item2, before.ItemId);
            string actualRemoveHand = ItemMaskName(ItemHeldMask(before.Item));
            if (!ReloadKnownHand(actualRemoveHand)) actualRemoveHand = before.ActualHand;
            // A release-button command belongs to the current gun holder;
            // manually pulling the magazine belongs to its actual holder.
            // Neither removal path uses the old insertion hand's recent cache.
            string removeHand = eject != null ? eject.Hand : actualRemoveHand;
            string insertHand = ReloadKnownHand(next.Hand) ? next.Hand : before.Hand;
            // The weapon may be holstered while a player removes its magazine.
            if (!PlayerHoldsWeapon(weapon) && !ReloadKnownHand(removeHand) && !ReloadKnownHand(insertHand)) return;
            string context = $"operation={operation}, buttonEject={eject != null}, " + WeaponContext(weapon);
            if ((edges & 1) != 0)
            {
                if (Emit("Weapon.MagazineRemoved", slide,
                    $"magazine={before.Name}, magazineId={before.ItemId}, rounds={before.Rounds}, operatingHand={removeHand}, {context}"))
                {
                    foreach (string hand in EventHands(removeHand))
                        _TrueGear.Play(hand + "RemoveMagazine");
                }
            }
            if ((edges & 2) != 0)
            {
                if (Emit("Weapon.MagazineInserted", slide,
                    $"magazine={next.Name}, magazineId={next.ItemId}, rounds={next.Rounds}, operatingHand={insertHand}, {context}"))
                {
                    foreach (string hand in EventHands(insertHand))
                        _TrueGear.Play(hand + "InsertMagazine");
                }
            }
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(MagazineSlide), "Start")]
    private static void ReloadMagazine_Start_Prefix(MagazineSlide __instance)
        => Safe("Reload.Magazine.StartBefore", () =>
        {
            CheckScene();
            ReloadStartingMagazines.Add((__instance.gameObject.scene.handle, __instance.GetInstanceID()));
        });

    [HarmonyPostfix, HarmonyPatch(typeof(MagazineSlide), "Start")]
    private static void ReloadMagazine_Start_Postfix(MagazineSlide __instance)
    {
        Safe("Reload.Magazine.StartAfter", () =>
        {
            ReloadStartingMagazines.Remove((__instance.gameObject.scene.handle, __instance.GetInstanceID()));
            ReloadObserveMagazine(__instance, "Start", true);
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(MagazineSlide), "attachMagazine")]
    private static void ReloadMagazine_Attach_Prefix(MagazineSlide __instance)
        => ReloadObserveMagazine(__instance, "attachMagazine.before");

    [HarmonyPostfix, HarmonyPatch(typeof(MagazineSlide), "attachMagazine")]
    private static void ReloadMagazine_Attach_Postfix(MagazineSlide __instance)
        => ReloadObserveMagazine(__instance, "attachMagazine.after");

    [HarmonyPrefix, HarmonyPatch(typeof(MagazineSlide), "detachMagazine")]
    private static void ReloadMagazine_Detach_Prefix(MagazineSlide __instance)
        => ReloadObserveMagazine(__instance, "detachMagazine.before");

    [HarmonyPostfix, HarmonyPatch(typeof(MagazineSlide), "detachMagazine")]
    private static void ReloadMagazine_Detach_Postfix(MagazineSlide __instance)
        => ReloadObserveMagazine(__instance, "detachMagazine.after");

    [HarmonyPrefix, HarmonyPatch(typeof(MagazineSlide), "EjectMagazine")]
    private static void ReloadMagazine_Eject_Prefix(MagazineSlide __instance, out ReloadMagazineEjectScope __state)
        => __state = ReloadBeginMagazineEject(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(MagazineSlide), "EjectMagazine")]
    private static void ReloadMagazine_Eject_Postfix(MagazineSlide __instance, ReloadMagazineEjectScope __state)
    {
        try { ReloadObserveMagazine(__instance, "EjectMagazine.after"); }
        finally { ReloadEndMagazineEject(__state); }
    }

    [HarmonyFinalizer, HarmonyPatch(typeof(MagazineSlide), "EjectMagazine")]
    private static void ReloadMagazine_Eject_Finalizer(ReloadMagazineEjectScope __state)
        => ReloadEndMagazineEject(__state);

    [HarmonyPostfix, HarmonyPatch(typeof(MagazineSlide), "LateUpdate")]
    private static void ReloadMagazine_LateUpdate_Postfix(MagazineSlide __instance)
        => ReloadObserveMagazine(__instance, "LateUpdate");

    private sealed class ReloadSlideSnapshot
    {
        public bool Valid;
        public bool SlidingBack;
        public bool Chambered;
        public string Hand = "Unknown";
        public RaycastWeapon Weapon;
    }

    private static ReloadSlideSnapshot ReloadReadSlide(WeaponSlide slide)
    {
        var state = new ReloadSlideSnapshot();
        Safe("Reload.ReadSlide", () =>
        {
            if (slide == null) return;
            state.Weapon = slide.parentWeapon != null ? slide.parentWeapon : slide.RaycastWeapon;
            state.SlidingBack = slide.slidingBack;
            state.Chambered = state.Weapon != null && state.Weapon.BulletInChamber;
            state.Hand = ItemHand(slide.thisGrabbable != null ? slide.thisGrabbable : slide);
            state.Valid = state.Weapon != null;
        });
        return state;
    }

    private static void ReloadReportChamber(RaycastWeapon weapon, bool before, string hand, string operation)
    {
        if (weapon == null || (!PlayerHoldsWeapon(weapon) && !ReloadKnownHand(hand))) return;
        bool after = weapon.BulletInChamber;
        if (before == after) return;
        string[] hands = EventHands(hand).ToArray();
        // An unknown source must not consume the edge before a known loading hand arrives.
        if (hands.Length == 0) return;
        var key = (weapon.gameObject.scene.handle, weapon.GetInstanceID());
        if (ReloadChamberEvents.TryGetValue(key, out var reported) &&
            reported.Frame == Time.frameCount && reported.Loaded == after) return;
        if (Emit(after ? "Weapon.ChamberLoaded" : "Weapon.ChamberUnloaded", weapon,
            $"before={before}, after={after}, operatingHand={hand}, operation={operation}, {WeaponContext(weapon)}"))
        {
            if (ReloadChamberEvents.Count >= 512 && !ReloadChamberEvents.ContainsKey(key)) ReloadChamberEvents.Clear();
            ReloadChamberEvents[key] = (Time.frameCount, after);
            foreach (string eventHand in hands)
                _TrueGear.Play(eventHand + (after ? "LoadChamber" : "UnloadChamber"));
        }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(RaycastWeapon), "OnWeaponCharged", new Type[] { typeof(bool) })]
    private static void ReloadWeapon_Charge_Prefix(RaycastWeapon __instance, out ReloadSlideSnapshot __state)
    {
        __state = new ReloadSlideSnapshot();
        var state = __state;
        Safe("Reload.ChargeBefore", () =>
        {
            state.Valid = true; state.Chambered = __instance.BulletInChamber; state.Weapon = __instance;
            state.Hand = __instance.ws != null ? ItemHand(__instance.ws.thisGrabbable) : "Unknown";
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(RaycastWeapon), "OnWeaponCharged", new Type[] { typeof(bool) })]
    private static void ReloadWeapon_Charge_Postfix(RaycastWeapon __instance, ReloadSlideSnapshot __state)
        => Safe("Reload.ChargeAfter", () =>
        {
            if (__state != null && __state.Valid)
                ReloadReportChamber(__instance, __state.Chambered, __state.Hand, "OnWeaponCharged");
        });

    [HarmonyPrefix, HarmonyPatch(typeof(WeaponSlide), "Update")]
    private static void ReloadSlide_Update_Prefix(WeaponSlide __instance, out ReloadSlideSnapshot __state)
        => __state = ReloadReadSlide(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(WeaponSlide), "Update")]
    private static void ReloadSlide_Update_Postfix(WeaponSlide __instance, ReloadSlideSnapshot __state)
        => Safe("Reload.SlideUpdate", () =>
        {
            if (__state == null || !__state.Valid || !ReloadKnownHand(__state.Hand)) return;
            if (__state.SlidingBack != __instance.slidingBack)
                LogManualSlide(__instance, __instance.slidingBack ? "Weapon.ManualSlideForward" : "Weapon.ManualSlideBack",
                    !__instance.slidingBack);
            ReloadReportChamber(__state.Weapon, __state.Chambered, __state.Hand, "WeaponSlide.Update");
        });


    private static void LogManualSlide(WeaponSlide slide, string eventName, bool movingBack)
    {
        var key = (slide.gameObject.scene.handle, slide.GetInstanceID());
        bool held = slide.thisGrabbable != null && slide.thisGrabbable.BeingHeld;
        string operatingHand;
        string handSource;
        if (movingBack)
        {
            // Automatic slide travel during firing must not start a manual-operation context.
            if (!held) return;
            operatingHand = HandOf(slide.thisGrabbable);
            handSource = "currentGrab";
            if (ManualSlideBackContexts.Count >= ManualSlideContextLimit && !ManualSlideBackContexts.ContainsKey(key))
                ManualSlideBackContexts.Clear();
            ManualSlideBackContexts[key] = (operatingHand, Time.realtimeSinceStartup);
        }
        else
        {
            // Consume once, including expired contexts. Released slides may spring forward
            // after BeingHeld and the grabber reference have already been cleared.
            bool hadContext = ManualSlideBackContexts.Remove(key, out var context);
            float age = Time.realtimeSinceStartup - context.Time;
            bool recentManualBack = hadContext && age >= 0f && age <= ManualSlideReturnSeconds;
            if (!held && !recentManualBack) return;
            operatingHand = held ? HandOf(slide.thisGrabbable) : context.Hand;
            handSource = held ? "currentGrab" : "recentManualSlideBack";
        }
        // Spring return after letting go is not a hand interaction and must
        // not consume the debounce for a subsequent manual movement.
        if (!held) return;
        RaycastWeapon weapon = slide.parentWeapon != null ? slide.parentWeapon : slide.RaycastWeapon;
        if (Emit(eventName, slide,
            $"operatingHand={operatingHand}, operatingHandSource={handSource}, slideHeld={held}, " +
            $"lockedBack={slide.LockedBack}, {WeaponContext(weapon)}", 0.1f))
        {
            foreach (string hand in EventHands(operatingHand))
                if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
        }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(WeaponSlide), "onSlideBack")]
    private static void WeaponSlide_Back_Postfix(WeaponSlide __instance)
    {
        Safe("WeaponSlide.onSlideBack", () => LogManualSlide(__instance, "Weapon.ManualSlideBack", true));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(WeaponSlide), "onSlideForward")]
    private static void WeaponSlide_Forward_Postfix(WeaponSlide __instance)
    {
        Safe("WeaponSlide.onSlideForward", () => LogManualSlide(__instance, "Weapon.ManualSlideForward", false));
    }

    private static void LogRevolverMechanism(Revolver revolver, string eventName)
    {
        if (!PlayerHoldsWeapon(revolver.RaycastWeapon)) return;
        if (Emit(eventName, revolver,
            $"open={revolver.IsOpen}, cocked={revolver.IsCocked}, rounds={revolver.CurrentBulletCount}, " +
            WeaponContext(revolver.RaycastWeapon), 0.1f))
        {
            WeaponGripSnapshot grip = WeaponReadGrip(revolver.RaycastWeapon);
            foreach (string hand in EventHands(grip.TwoHanded ? "Left+Right" : WeaponHandName(grip.Primary)))
            {
                switch (eventName)
                {
                    case "Revolver.OpenCallback":
                    case "Revolver.CloseCallback":
                        if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
                        break;
                    // Cock is only a Wand-controller alias for Open in this build.
                    // The nested Open callback already reports the interaction.
                    case "Revolver.CockCallback": break;
                }
            }
        }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Revolver), "Open")]
    private static void Revolver_Open_Postfix(Revolver __instance)
    {
        Safe("Revolver.Open", () => LogRevolverMechanism(__instance, "Revolver.OpenCallback"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Revolver), "Close")]
    private static void Revolver_Close_Postfix(Revolver __instance)
    {
        Safe("Revolver.Close", () => LogRevolverMechanism(__instance, "Revolver.CloseCallback"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Revolver), "Cock")]
    private static void Revolver_Cock_Postfix(Revolver __instance)
    {
        Safe("Revolver.Cock", () => LogRevolverMechanism(__instance, "Revolver.CockCallback"));
    }

    private static void LogMosinMechanism(Mosin mosin, string eventName)
    {
        if (!PlayerHoldsWeapon(mosin.RaycastWeapon)) return;
        if (Emit(eventName, mosin,
            $"open={mosin.IsOpen}, rounds={mosin.CurrentBulletCount}, {WeaponContext(mosin.RaycastWeapon)}", 0.1f))
        {
            WeaponGripSnapshot grip = WeaponReadGrip(mosin.RaycastWeapon);
            foreach (string hand in EventHands(grip.TwoHanded ? "Left+Right" : WeaponHandName(grip.Primary)))
            {
                switch (eventName)
                {
                    case "Mosin.OpenCallback":
                    case "Mosin.CloseCallback":
                        if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
                        break;
                }
            }
        }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Mosin), "Open")]
    private static void Mosin_Open_Postfix(Mosin __instance)
    {
        Safe("Mosin.Open", () => LogMosinMechanism(__instance, "Mosin.OpenCallback"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Mosin), "Close")]
    private static void Mosin_Close_Postfix(Mosin __instance)
    {
        Safe("Mosin.Close", () => LogMosinMechanism(__instance, "Mosin.CloseCallback"));
    }

    private static void LogObrezMechanism(Obrez obrez, string eventName)
    {
        if (!PlayerHoldsWeapon(obrez.RaycastWeapon)) return;
        if (Emit(eventName, obrez,
            $"open={obrez.IsOpen}, rounds={obrez.CurrentBulletCount}, mode={obrez.FireMode}, " +
            WeaponContext(obrez.RaycastWeapon), 0.1f))
        {
            WeaponGripSnapshot grip = WeaponReadGrip(obrez.RaycastWeapon);
            switch (eventName)
            {
                case "Obrez.OpenCallback":
                    foreach (string hand in EventHands(grip.TwoHanded ? "Left+Right" : WeaponHandName(grip.Primary)))
                        if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
                    break;
                case "Obrez.CloseCallback":
                    foreach (string hand in EventHands(grip.TwoHanded ? "Left+Right" : WeaponHandName(grip.Primary)))
                        if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
                    break;
                // Cock delegates to Open for Wand controllers and otherwise does nothing.
                case "Obrez.CockCallback":
                    break;
                case "Obrez.FireModeSwitchCallback":
                    foreach (string hand in EventHands(WeaponHandName(WeaponReadGrip(obrez.RaycastWeapon).Primary)))
                        if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
                    break;
            }
        }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Obrez), "Open")]
    private static void Obrez_Open_Postfix(Obrez __instance)
    {
        Safe("Obrez.Open", () => LogObrezMechanism(__instance, "Obrez.OpenCallback"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Obrez), "Close")]
    private static void Obrez_Close_Postfix(Obrez __instance)
    {
        Safe("Obrez.Close", () => LogObrezMechanism(__instance, "Obrez.CloseCallback"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Obrez), "Cock")]
    private static void Obrez_Cock_Postfix(Obrez __instance)
    {
        Safe("Obrez.Cock", () => LogObrezMechanism(__instance, "Obrez.CockCallback"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(CrossbowBolt), "ShootArrow")]
    private static void CrossbowBolt_ShootArrow_Postfix(CrossbowBolt __instance, GameObject shooterCrossbow, float shootingForce)
    {
        Safe("CrossbowBolt.ShootArrow", () =>
        {
            Grabbable grab = shooterCrossbow != null ? shooterCrossbow.GetComponentInParent<Grabbable>() : null;
            string source = shooterCrossbow != null ? shooterCrossbow.name : "Unknown";
            RaycastWeapon weapon = shooterCrossbow != null ? shooterCrossbow.GetComponentInParent<RaycastWeapon>() : null;
            WeaponGripSnapshot grip = weapon != null ? WeaponReadGrip(weapon) : null;
            bool grabHeld = grab != null && grab.BeingHeld;
            bool held = (grip != null && grip.Held) || grabHeld;
            string hand = grip != null && grip.Held
                ? grip.TwoHanded ? "Left+Right" : WeaponHandName(grip.Primary)
                : "Unknown";
            // A related weapon may use a different grab component. Only fall back to current holders.
            if (!EventHands(hand).Any() && grabHeld) hand = ItemMaskName(ItemHeldMask(grab));
            Component classificationSource = shooterCrossbow != null ? shooterCrossbow.transform : __instance;
            if (Emit("Crossbow.ArrowLaunchCallback", __instance,
                WeaponTypeContext(weapon, classificationSource, "Crossbow") +
                $", crossbow={source}, hand={hand}, held={held}, playerActionUnconfirmed={!held}, force={Float(shootingForce)}"))
            {
                if (!held) return;
                foreach (string eventHand in EventHands(hand))
                    _TrueGear.Play(eventHand + "CrossbowShoot");
            }
        });
    }

    // Fire also enters ShortCircuit in this build; keep this observation diagnostic only.
    [HarmonyPostfix, HarmonyPatch(typeof(EnergyRifle), "Fire")]
    private static void EnergyRifle_Fire_Postfix(EnergyRifle __instance)
    {
        Safe("EnergyRifle.Fire", () =>
        {
            if (!PlayerHoldsWeapon(__instance.weapon)) return;
            Emit("EnergyRifle.FireCallback", __instance,
                $"charge={Float(__instance.currentCharge)}, charging={__instance.isCharging}, {WeaponContext(__instance.weapon, __instance, "EnergyRifle")}");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(EnergyRifle), "ShortCircuit")]
    private static void EnergyRifle_ShortCircuit_Postfix(EnergyRifle __instance)
    {
        Safe("EnergyRifle.ShortCircuit", () =>
        {
            if (!PlayerHoldsWeapon(__instance.weapon)) return;
            // Fire always calls this method; most calls do not actually short circuit.
            // Any real player damage is observed separately by the damage hooks.
            Emit("EnergyRifle.ShortCircuitCallback", __instance, WeaponContext(__instance.weapon), 0.15f);
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(EnergyRifle), "Update")]
    private static void EnergyRifle_Update_Postfix(EnergyRifle __instance)
    {
        Safe("EnergyRifle.Update", () =>
        {
            if (!Sample(__instance, "energy-charge", 0.15f)) return;
            // Keep observing after release so a charging stop can still be seen.
            Observe(__instance, "EnergyRifle.ChargingFlagObserved", __instance.isCharging);
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Flamethrower), "FixedUpdate")]
    private static void Flamethrower_FixedUpdate_Postfix(Flamethrower __instance)
    {
        Safe("Flamethrower.FixedUpdate", () =>
        {
            if (!Sample(__instance, "flame-state", 0.15f)) return;
            // Actual Unity state observations, not TryingToShoot attempts. These can correlate;
            // they must not become three simultaneous haptic effects.
            if (__instance.Flames != null)
                Observe(__instance, "Flamethrower.ParticlesPlayingObserved", __instance.Flames.isPlaying);
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(WeaponFiremodeSwitcher), "Switching")]
    private static void WeaponFiremodeSwitcher_Switching_Postfix(WeaponFiremodeSwitcher __instance)
    {
        Safe("WeaponFiremodeSwitcher.Switching", () =>
        {
            Grabbable grab = __instance.GetComponentInParent<Grabbable>();
            if (grab == null || !grab.BeingHeld) return;
            if (Emit("Weapon.FireModeSwitchCallback", __instance,
                $"mode={__instance.FireMode}, hand={HandOf(grab)}", 0.1f))
            {
                foreach (string hand in EventHands(HandOf(grab)))
                    if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
            }
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Obrez), "SwitchFireMode")]
    private static void Obrez_SwitchFireMode_Postfix(Obrez __instance)
    {
        Safe("Obrez.SwitchFireMode", () => LogObrezMechanism(__instance, "Obrez.FireModeSwitchCallback"));
    }

    private static readonly Dictionary<(int Scene, int Item, int Target), float> MeleeImpactPhysicsSteps = new();

    internal static bool MeleeImpactFirst(int scene, int item, int target, float physicsTime)
    {
        var key = (scene, item, target);
        if (MeleeImpactPhysicsSteps.TryGetValue(key, out float previous) && previous == physicsTime)
            return false;
        if (MeleeImpactPhysicsSteps.Count >= 8192) MeleeImpactPhysicsSteps.Clear();
        MeleeImpactPhysicsSteps[key] = physicsTime;
        return true;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(DamageCollider), "OnCollisionEvent")]
    private static void DamageCollider_OnCollisionEvent_Postfix(DamageCollider __instance, Collision collision)
    {
        Safe("DamageCollider.OnCollisionEvent", () =>
        {
            Grabbable grab = __instance.grabbable != null
                ? __instance.grabbable : __instance.GetComponentInParent<Grabbable>();
            if (grab == null || !grab.BeingHeld || collision == null) return;
            if (__instance.IsEnemyVGO || __instance.IsCultistKnife) return;
            float speed = collision.relativeVelocity.magnitude;
            if (speed < 0.2f) return; // Ignore resting contact; not the game's damage threshold.
            string target = collision.gameObject == null ? "unknown" : collision.gameObject.name;
            if (Emit("Melee.CollisionObserved", __instance,
                $"hand={HandOf(grab)}, target={target}, relativeSpeed={Float(speed)}, " +
                $"knife={__instance.IsKnife}, bayonet={__instance.IsBayonet}, hammer={__instance.IsHammer}, " +
                "damageResult=unverified", 0.12f))
            {
                string[] hands = EventHands(HandOf(grab)).ToArray();
                if (hands.Length == 0 || collision.gameObject == null) return;
                Transform targetRoot = collision.gameObject.transform.root;
                if (targetRoot == null) return;
                // Several colliders can report one impact in the same physics step.
                // Keep independent targets and later physics steps separate.
                if (!MeleeImpactFirst(grab.gameObject.scene.handle, grab.GetInstanceID(),
                    targetRoot.GetInstanceID(), Time.fixedTime)) return;
                foreach (string hand in hands)
                    _TrueGear.Play(hand + "MeleeImpact");
            }
        });
    }

    #endregion

    #region Ammunition interactions

    private sealed class AmmoCountSnapshot
    {
        internal bool Valid;
        internal int Count;
        internal string Context;
        internal string Hand;
    }

    private sealed class AmmoCountWatch
    {
        internal bool PlayerContact;
        internal Component Source;
        internal int Count;
        internal float Until;
        internal string Context;
        internal string Hand;
    }

    private sealed class AmmoSlotSnapshot
    {
        internal bool Valid;
        internal bool Loaded;
        internal int ItemId;
        internal string Context;
        internal string Hand;
    }

    private static readonly Dictionary<(int Scene, int Id), AmmoCountWatch> AmmoCountWatches = new();

    private static string AmmoKind(Component source)
    {
        if (source is BulletsDestoyer) return "Magazine";
        if (source is AmmoBox) return "Box";
        if (source is RevolverSpeedloader) return "Speedloader";
        if (source is StripperClip) return "StripperClip";
        if (source is Revolver) return "Revolver";
        if (source is Mosin) return "Mosin";
        if (source is Obrez) return "Obrez";
        return "Unknown";
    }

    private static int ReadAmmoCount(Component source)
    {
        if (source is BulletsDestoyer magazine)
        {
            // CurrentBulletCount is updated later from MagBulletCounter, which
            // itself refreshes on FixedUpdate. Read the live bullet hierarchy.
            return magazine.BulletHolder != null ? magazine.BulletHolder.transform.childCount : magazine.CurrentBulletCount;
        }
        if (source is AmmoBox box) return box.CurrentBulletCount;
        if (source is RevolverSpeedloader speedloader) return speedloader.CurrentBulletCount;
        if (source is StripperClip clip) return clip.CurrentBulletCount;
        if (source is Revolver revolver) return revolver.CurrentBulletCount;
        if (source is Mosin mosin) return mosin.CurrentBulletCount;
        if (source is Obrez obrez) return obrez.CurrentBulletCount;
        throw new InvalidOperationException("Unsupported ammo container.");
    }

    private static string AmmoContact(Component source, string operation, Collider other)
    {
        string details = $"operation={operation}, containerHand={ItemHand(source)}";
        if (other != null)
            details += $", incoming={ObjectName(other.gameObject)}, incomingHand={ItemHand(other)}";
        return details;
    }

    // One last-observed count is shared by native callbacks, coroutine follow-up,
    // and component updates. Nothing is emitted when the count stays unchanged.
    private static readonly HashSet<(int Scene, int Id)> AmmoStartingSources = new();

    internal static int ReloadAmmoDelta(int before, int after, bool playerInvolved, bool mountedWeapon, bool explicitUnload)
        => !playerInvolved || before == after || (after < before && mountedWeapon && !explicitUnload)
            ? 0 : after - before;

    private static RaycastWeapon AmmoSourceWeapon(Component source)
    {
        if (source is Revolver revolver) return revolver.RaycastWeapon;
        if (source is Mosin mosin) return mosin.RaycastWeapon;
        if (source is Obrez obrez) return obrez.RaycastWeapon;
        RaycastWeapon parentWeapon = source.GetComponentInParent<RaycastWeapon>();
        if (parentWeapon != null) return parentWeapon;
        // Some magazines use a joint instead of a parent transform. Match the
        // authoritative seated item as well, so shooting cannot look like unloading.
        if (source is BulletsDestoyer)
        {
            Grabbable item = ItemGrabbable(source);
            if (item != null)
                foreach (var mounted in ReloadMagazines.Values)
                    if (mounted.ItemId == item.GetInstanceID()) return mounted.Weapon;
        }
        return null;
    }

    private static bool AmmoPlayerContact(Component source, Collider other = null)
        => ReloadKnownHand(ItemHand(source)) || (other != null && ReloadKnownHand(ItemHand(other)));

    private static void ReportAmmoCount(Component source, AmmoCountWatch watch, int after, string observation)
    {
        int before = watch.Count;
        watch.Count = after;
        if (before == after || AmmoStartingSources.Contains((source.gameObject.scene.handle, source.GetInstanceID()))) return;
        RaycastWeapon weapon = AmmoSourceWeapon(source);
        bool activeContact = Time.realtimeSinceStartup <= watch.Until;
        bool player = ReloadKnownHand(ItemHand(source)) || PlayerHoldsWeapon(weapon) || (activeContact && watch.PlayerContact);
        bool explicitUnload = activeContact && (watch.Context.Contains("SpawnBullet", StringComparison.Ordinal) ||
            watch.Context.Contains("EjectBullets", StringComparison.Ordinal));
        // Mounted ammunition falls during firing and automatic chambering too.
        // Those deltas update the baseline but never claim manual unloading.
        int delta = ReloadAmmoDelta(before, after, player, weapon != null, explicitUnload);
        if (delta == 0) return;
        if (Emit("Ammo." + AmmoKind(source) + (delta > 0 ? ".RoundsAdded" : ".RoundsRemoved"), source,
            $"before={before}, after={after}, delta={delta}, hand={ItemHand(source)}, observation={observation}, " +
            (activeContact ? watch.Context + ", " : "operation=count state changed, ") + WeaponContext(weapon, source)))
        {
            string operation = delta > 0 ? "Load" : "Unload";
            foreach (string hand in EventHands(activeContact ? watch.Hand : ItemHand(source)))
            {
                switch (AmmoKind(source))
                {
                    case "Magazine": _TrueGear.Play(hand + operation + "Magazine"); break;
                    case "Box": _TrueGear.Play(hand + operation + "AmmoBox"); break;
                    case "Speedloader": _TrueGear.Play(hand + operation + "Speedloader"); break;
                    case "StripperClip": _TrueGear.Play(hand + operation + "StripperClip"); break;
                    case "Revolver": _TrueGear.Play(hand + operation + "Revolver"); break;
                    case "Mosin": _TrueGear.Play(hand + operation + "Mosin"); break;
                    case "Obrez": _TrueGear.Play(hand + operation + "Obrez"); break;
                    default: _TrueGear.Play(hand + operation + "UnknownAmmoContainer"); break;
                }
            }
        }
    }

    private static void ObserveAmmoCount(Component source, string observation, bool seed = false)
    {
        Safe("Ammo.Count." + observation, () =>
        {
            CheckScene();
            if (source == null) return;
            var key = (source.gameObject.scene.handle, source.GetInstanceID());
            int after = ReadAmmoCount(source);
            if (!AmmoCountWatches.TryGetValue(key, out var watch) || seed)
            {
                if (AmmoCountWatches.Count >= 1024 && !AmmoCountWatches.ContainsKey(key)) AmmoCountWatches.Clear();
                AmmoCountWatches[key] = new AmmoCountWatch { Source = source, Count = after, Context = "initialization" };
                return;
            }
            ReportAmmoCount(source, watch, after, observation);
        });
    }

    private static AmmoCountSnapshot CaptureAmmoCount(Component source, string operation, Collider other = null)
    {
        var snapshot = new AmmoCountSnapshot();
        Safe("Ammo.Capture." + operation, () =>
        {
            ObserveAmmoCount(source, operation + ".before");
            snapshot.Count = ReadAmmoCount(source);
            snapshot.Context = AmmoContact(source, operation, other);
            snapshot.Hand = other != null ? ItemHand(other) : ItemHand(source);
            snapshot.Valid = true;
            var key = (source.gameObject.scene.handle, source.GetInstanceID());
            AmmoCountWatch watch = AmmoCountWatches[key];
            watch.Until = Time.realtimeSinceStartup + 3f;
            watch.Context = snapshot.Context;
            watch.Hand = snapshot.Hand;
            watch.PlayerContact = AmmoPlayerContact(source, other);
        });
        return snapshot;
    }

    private static void CompleteAmmoCount(Component source, AmmoCountSnapshot snapshot)
    {
        if (snapshot == null || !snapshot.Valid) return;
        ObserveAmmoCount(source, "native interaction completed");
    }

    private static void AmmoTakeRoundRequest(Component source)
    {
        // SpawnBullet can be rejected by the game. The shared state observer
        // reports only its actual count delta, including delayed coroutines.
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "Update")]
    private static void PlayerBase_Update_PendingAmmo_Postfix(PlayerBase __instance)
    {
        Safe("Ammo.PollPendingCounts", () =>
        {
            if (AmmoCountWatches.Count == 0 || !Sample(__instance, "Ammo.PendingCounts", .1f)) return;
            foreach (var pair in AmmoCountWatches.ToArray())
            {
                if (pair.Value.Source == null || pair.Key.Scene != pair.Value.Source.gameObject.scene.handle)
                {
                    AmmoCountWatches.Remove(pair.Key);
                    continue;
                }
                ObserveAmmoCount(pair.Value.Source, "Player.Update");
            }
        });
    }

    private static void ObserveAmmoRefillContact(Component source, Collider other)
    {
        Safe("Ammo.RefillContact", () =>
        {
            if (!Sample(source, "Ammo.RefillContact", .1f)) return;
            CaptureAmmoCount(source, "OnTriggerStay", other);
        });
    }

    private static void AmmoBeginStart(Component source)
        => Safe("Ammo.StartBefore", () =>
        {
            CheckScene();
            AmmoStartingSources.Add((source.gameObject.scene.handle, source.GetInstanceID()));
        });

    private static void AmmoEndStart(Component source)
        => Safe("Ammo.StartAfter", () =>
        {
            AmmoStartingSources.Remove((source.gameObject.scene.handle, source.GetInstanceID()));
            ObserveAmmoCount(source, "Start", true);
        });

    [HarmonyPrefix, HarmonyPatch(typeof(BulletsDestoyer), "Start")]
    private static void AmmoMagazine_Start_Prefix(BulletsDestoyer __instance) => AmmoBeginStart(__instance);
    [HarmonyPostfix, HarmonyPatch(typeof(BulletsDestoyer), "Start")]
    private static void AmmoMagazine_Start_Postfix(BulletsDestoyer __instance) => AmmoEndStart(__instance);
    [HarmonyPostfix, HarmonyPatch(typeof(BulletsDestoyer), "Update")]
    private static void AmmoMagazine_Update_Postfix(BulletsDestoyer __instance) => ObserveAmmoCount(__instance, "Magazine.Update");

    [HarmonyPrefix, HarmonyPatch(typeof(AmmoBox), "Start")]
    private static void AmmoBox_Start_Prefix(AmmoBox __instance) => AmmoBeginStart(__instance);
    [HarmonyPostfix, HarmonyPatch(typeof(AmmoBox), "Start")]
    private static void AmmoBox_Start_Postfix(AmmoBox __instance) => AmmoEndStart(__instance);
    [HarmonyPostfix, HarmonyPatch(typeof(AmmoBox), "Update")]
    private static void AmmoBox_Update_Postfix(AmmoBox __instance) => ObserveAmmoCount(__instance, "AmmoBox.Update");

    [HarmonyPrefix, HarmonyPatch(typeof(RevolverSpeedloader), "Start")]
    private static void AmmoSpeedloader_Start_Prefix(RevolverSpeedloader __instance) => AmmoBeginStart(__instance);
    [HarmonyPostfix, HarmonyPatch(typeof(RevolverSpeedloader), "Start")]
    private static void AmmoSpeedloader_Start_Postfix(RevolverSpeedloader __instance) => AmmoEndStart(__instance);
    [HarmonyPostfix, HarmonyPatch(typeof(RevolverSpeedloader), "Update")]
    private static void AmmoSpeedloader_Update_Postfix(RevolverSpeedloader __instance) => ObserveAmmoCount(__instance, "Speedloader.Update");

    [HarmonyPrefix, HarmonyPatch(typeof(StripperClip), "Start")]
    private static void AmmoClip_Start_Prefix(StripperClip __instance) => AmmoBeginStart(__instance);
    [HarmonyPostfix, HarmonyPatch(typeof(StripperClip), "Start")]
    private static void AmmoClip_Start_Postfix(StripperClip __instance) => AmmoEndStart(__instance);
    [HarmonyPostfix, HarmonyPatch(typeof(StripperClip), "Update")]
    private static void AmmoClip_Update_Postfix(StripperClip __instance) => ObserveAmmoCount(__instance, "StripperClip.Update");

    [HarmonyPrefix, HarmonyPatch(typeof(Revolver), "Start")]
    private static void AmmoRevolver_Start_Prefix(Revolver __instance) => AmmoBeginStart(__instance);
    [HarmonyPostfix, HarmonyPatch(typeof(Revolver), "Start")]
    private static void AmmoRevolver_Start_Postfix(Revolver __instance) => AmmoEndStart(__instance);

    [HarmonyPrefix, HarmonyPatch(typeof(Mosin), "Start")]
    private static void AmmoMosin_Start_Prefix(Mosin __instance) => AmmoBeginStart(__instance);
    [HarmonyPostfix, HarmonyPatch(typeof(Mosin), "Start")]
    private static void AmmoMosin_Start_Postfix(Mosin __instance) => AmmoEndStart(__instance);
    [HarmonyPostfix, HarmonyPatch(typeof(Mosin), "LateUpdate")]
    private static void AmmoMosin_LateUpdate_Postfix(Mosin __instance) => ObserveAmmoCount(__instance, "Mosin.LateUpdate");

    [HarmonyPrefix, HarmonyPatch(typeof(Obrez), "Start")]
    private static void AmmoObrez_Start_Prefix(Obrez __instance) => AmmoBeginStart(__instance);
    [HarmonyPostfix, HarmonyPatch(typeof(Obrez), "Start")]
    private static void AmmoObrez_Start_Postfix(Obrez __instance) => AmmoEndStart(__instance);


    [HarmonyPostfix, HarmonyPatch(typeof(BulletsDestoyer), "OnTriggerStay", new Type[] { typeof(Collider) })]
    private static void AmmoMagazine_RefillContact_Postfix(BulletsDestoyer __instance, Collider other)
        => ObserveAmmoRefillContact(__instance, other);

    [HarmonyPostfix, HarmonyPatch(typeof(AmmoBox), "OnTriggerStay", new Type[] { typeof(Collider) })]
    private static void AmmoBox_RefillContact_Postfix(AmmoBox __instance, Collider other)
        => ObserveAmmoRefillContact(__instance, other);

    [HarmonyPostfix, HarmonyPatch(typeof(RevolverSpeedloader), "OnTriggerStay", new Type[] { typeof(Collider) })]
    private static void AmmoSpeedloader_RefillContact_Postfix(RevolverSpeedloader __instance, Collider other)
        => ObserveAmmoRefillContact(__instance, other);

    [HarmonyPostfix, HarmonyPatch(typeof(StripperClip), "OnTriggerStay", new Type[] { typeof(Collider) })]
    private static void AmmoStripperClip_RefillContact_Postfix(StripperClip __instance, Collider other)
        => ObserveAmmoRefillContact(__instance, other);

    // BulletsDestoyer is the game's actual magazine component name (including its spelling).
    [HarmonyPrefix, HarmonyPatch(typeof(BulletsDestoyer), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoMagazine_Contact_Prefix(BulletsDestoyer __instance, Collider other, out AmmoCountSnapshot __state)
        => __state = CaptureAmmoCount(__instance, "OnTriggerEnter", other);
    [HarmonyPostfix, HarmonyPatch(typeof(BulletsDestoyer), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoMagazine_Contact_Postfix(BulletsDestoyer __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(BulletsDestoyer), "SpawnBullet")]
    private static void AmmoMagazine_Spawn_Prefix(BulletsDestoyer __instance, out AmmoCountSnapshot __state)
    {
        __state = CaptureAmmoCount(__instance, "SpawnBullet");
        AmmoTakeRoundRequest(__instance);
    }
    [HarmonyPostfix, HarmonyPatch(typeof(BulletsDestoyer), "SpawnBullet")]
    private static void AmmoMagazine_Spawn_Postfix(BulletsDestoyer __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(BulletsDestoyer), "RemoveAmmo2")]
    private static void AmmoMagazine_Remove_Prefix(BulletsDestoyer __instance, out AmmoCountSnapshot __state)
        => __state = CaptureAmmoCount(__instance, "RemoveAmmo2");
    [HarmonyPostfix, HarmonyPatch(typeof(BulletsDestoyer), "RemoveAmmo2")]
    private static void AmmoMagazine_Remove_Postfix(BulletsDestoyer __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(AmmoBox), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoBox_Contact_Prefix(AmmoBox __instance, Collider other, out AmmoCountSnapshot __state)
        => __state = CaptureAmmoCount(__instance, "OnTriggerEnter", other);
    [HarmonyPostfix, HarmonyPatch(typeof(AmmoBox), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoBox_Contact_Postfix(AmmoBox __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(AmmoBox), "SpawnBullet")]
    private static void AmmoBox_Spawn_Prefix(AmmoBox __instance, out AmmoCountSnapshot __state)
    {
        __state = CaptureAmmoCount(__instance, "SpawnBullet");
        AmmoTakeRoundRequest(__instance);
    }
    [HarmonyPostfix, HarmonyPatch(typeof(AmmoBox), "SpawnBullet")]
    private static void AmmoBox_Spawn_Postfix(AmmoBox __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(AmmoBox), "AddAmmo")]
    private static void AmmoBox_Add_Prefix(AmmoBox __instance, out AmmoCountSnapshot __state)
        => __state = CaptureAmmoCount(__instance, "AddAmmo");
    [HarmonyPostfix, HarmonyPatch(typeof(AmmoBox), "AddAmmo")]
    private static void AmmoBox_Add_Postfix(AmmoBox __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(AmmoBox), "RemoveAmmo")]
    private static void AmmoBox_Remove_Prefix(AmmoBox __instance, out AmmoCountSnapshot __state)
        => __state = CaptureAmmoCount(__instance, "RemoveAmmo");
    [HarmonyPostfix, HarmonyPatch(typeof(AmmoBox), "RemoveAmmo")]
    private static void AmmoBox_Remove_Postfix(AmmoBox __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(RevolverSpeedloader), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoSpeedloader_Contact_Prefix(RevolverSpeedloader __instance, Collider other, out AmmoCountSnapshot __state)
        => __state = CaptureAmmoCount(__instance, "OnTriggerEnter", other);
    [HarmonyPostfix, HarmonyPatch(typeof(RevolverSpeedloader), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoSpeedloader_Contact_Postfix(RevolverSpeedloader __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(RevolverSpeedloader), "SpawnBullet")]
    private static void AmmoSpeedloader_Spawn_Prefix(RevolverSpeedloader __instance, out AmmoCountSnapshot __state)
    {
        __state = CaptureAmmoCount(__instance, "SpawnBullet");
        AmmoTakeRoundRequest(__instance);
    }
    [HarmonyPostfix, HarmonyPatch(typeof(RevolverSpeedloader), "SpawnBullet")]
    private static void AmmoSpeedloader_Spawn_Postfix(RevolverSpeedloader __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(RevolverSpeedloader), "RemoveAmmo2")]
    private static void AmmoSpeedloader_Remove_Prefix(RevolverSpeedloader __instance, out AmmoCountSnapshot __state)
        => __state = CaptureAmmoCount(__instance, "RemoveAmmo2");
    [HarmonyPostfix, HarmonyPatch(typeof(RevolverSpeedloader), "RemoveAmmo2")]
    private static void AmmoSpeedloader_Remove_Postfix(RevolverSpeedloader __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(RevolverSpeedloader), "Unload", new Type[] { typeof(int) })]
    private static void AmmoSpeedloader_Unload_Prefix(RevolverSpeedloader __instance, int bullets, out AmmoCountSnapshot __state)
        => __state = CaptureAmmoCount(__instance, $"Unload(requested={bullets})");
    [HarmonyPostfix, HarmonyPatch(typeof(RevolverSpeedloader), "Unload", new Type[] { typeof(int) })]
    private static void AmmoSpeedloader_Unload_Postfix(RevolverSpeedloader __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(StripperClip), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoStripperClip_Contact_Prefix(StripperClip __instance, Collider other, out AmmoCountSnapshot __state)
        => __state = CaptureAmmoCount(__instance, "OnTriggerEnter", other);
    [HarmonyPostfix, HarmonyPatch(typeof(StripperClip), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoStripperClip_Contact_Postfix(StripperClip __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(StripperClip), "SpawnBullet")]
    private static void AmmoStripperClip_Spawn_Prefix(StripperClip __instance, out AmmoCountSnapshot __state)
    {
        __state = CaptureAmmoCount(__instance, "SpawnBullet");
        AmmoTakeRoundRequest(__instance);
    }
    [HarmonyPostfix, HarmonyPatch(typeof(StripperClip), "SpawnBullet")]
    private static void AmmoStripperClip_Spawn_Postfix(StripperClip __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(StripperClip), "RemoveAmmo2")]
    private static void AmmoStripperClip_Remove_Prefix(StripperClip __instance, out AmmoCountSnapshot __state)
        => __state = CaptureAmmoCount(__instance, "RemoveAmmo2");
    [HarmonyPostfix, HarmonyPatch(typeof(StripperClip), "RemoveAmmo2")]
    private static void AmmoStripperClip_Remove_Postfix(StripperClip __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(StripperClip), "Unload", new Type[] { typeof(int) })]
    private static void AmmoStripperClip_Unload_Prefix(StripperClip __instance, int bullets, out AmmoCountSnapshot __state)
        => __state = CaptureAmmoCount(__instance, $"Unload(requested={bullets})");
    [HarmonyPostfix, HarmonyPatch(typeof(StripperClip), "Unload", new Type[] { typeof(int) })]
    private static void AmmoStripperClip_Unload_Postfix(StripperClip __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(Revolver), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoRevolver_Contact_Prefix(Revolver __instance, Collider other, out AmmoCountSnapshot __state)
        => __state = CaptureAmmoCount(__instance, "OnTriggerEnter", other);
    [HarmonyPostfix, HarmonyPatch(typeof(Revolver), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoRevolver_Contact_Postfix(Revolver __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(Revolver), "EjectBullets")]
    private static void AmmoRevolver_EjectRounds_Prefix(Revolver __instance, out AmmoCountSnapshot __state)
    {
        __state = CaptureAmmoCount(__instance, "EjectBullets");
        Safe("Revolver.EjectBullets.Request", () =>
        {
            Emit("Ammo.Revolver.EjectRoundsRequested", __instance,
                $"rounds={__instance.CurrentBulletCount}, hand={ItemHand(__instance)}", .2f);
        });
    }
    [HarmonyPostfix, HarmonyPatch(typeof(Revolver), "EjectBullets")]
    private static void AmmoRevolver_EjectRounds_Postfix(Revolver __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPostfix, HarmonyPatch(typeof(Revolver), "EjectShells")]
    private static void AmmoRevolver_EjectShells_Postfix(Revolver __instance)
    {
        Safe("Revolver.EjectShells", () =>
        {
            if (Emit("Ammo.Revolver.EjectShellsRequested", __instance,
                $"emptyShellsAfterCall={__instance.EmptyShellsCount}, hand={ItemHand(__instance)}; " +
                "request does not prove completion of delayed ejection", .2f))
            {
                WeaponGripSnapshot grip = WeaponReadGrip(__instance.RaycastWeapon);
                foreach (string hand in EventHands(grip.TwoHanded ? "Left+Right" : WeaponHandName(grip.Primary)))
                    _TrueGear.Play(hand + "RevolverEjectShellsRequest");
            }
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Mosin), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoMosin_Contact_Prefix(Mosin __instance, Collider other, out AmmoCountSnapshot __state)
        => __state = CaptureAmmoCount(__instance, "OnTriggerEnter", other);
    [HarmonyPostfix, HarmonyPatch(typeof(Mosin), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoMosin_Contact_Postfix(Mosin __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(Obrez), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoObrez_Contact_Prefix(Obrez __instance, Collider other, out AmmoCountSnapshot __state)
        => __state = CaptureAmmoCount(__instance, "OnTriggerEnter", other);
    [HarmonyPostfix, HarmonyPatch(typeof(Obrez), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoObrez_Contact_Postfix(Obrez __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(Obrez), "EjectBullets")]
    private static void AmmoObrez_EjectRounds_Prefix(Obrez __instance, out AmmoCountSnapshot __state)
    {
        __state = CaptureAmmoCount(__instance, "EjectBullets");
        Safe("Obrez.EjectBullets.Request", () =>
        {
            Emit("Ammo.Obrez.EjectRoundsRequested", __instance,
                $"rounds={__instance.CurrentBulletCount}, hand={ItemHand(__instance)}", .2f);
        });
    }
    [HarmonyPostfix, HarmonyPatch(typeof(Obrez), "EjectBullets")]
    private static void AmmoObrez_EjectRounds_Postfix(Obrez __instance, AmmoCountSnapshot __state)
        => CompleteAmmoCount(__instance, __state);

    [HarmonyPostfix, HarmonyPatch(typeof(Obrez), "EjectShells")]
    private static void AmmoObrez_EjectShells_Postfix(Obrez __instance)
    {
        Safe("Obrez.EjectShells", () =>
        {
            if (Emit("Ammo.Obrez.EjectShellsRequested", __instance,
                $"emptyShellsAfterCall={__instance.EmptyShellsCount}, hand={ItemHand(__instance)}; " +
                "request does not prove completion of delayed ejection", .2f))
            {
                WeaponGripSnapshot grip = WeaponReadGrip(__instance.RaycastWeapon);
                foreach (string hand in EventHands(grip.TwoHanded ? "Left+Right" : WeaponHandName(grip.Primary)))
                    _TrueGear.Play(hand + "ObrezEjectShellsRequest");
            }
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(BulletInsert), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoBulletInsert_Contact_Prefix(BulletInsert __instance, Collider other, out AmmoSlotSnapshot __state)
    {
        var snapshot = new AmmoSlotSnapshot();
        Safe("BulletInsert.Capture", () =>
        {
            if (__instance.Weapon == null) return;
            snapshot.Loaded = __instance.Weapon.BulletInChamber;
            snapshot.Context = AmmoContact(__instance, "OnTriggerEnter", other);
            snapshot.Hand = other != null ? ItemHand(other) : ItemHand(__instance);
            snapshot.Valid = true;
        });
        __state = snapshot;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(BulletInsert), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoBulletInsert_Contact_Postfix(BulletInsert __instance, AmmoSlotSnapshot __state)
    {
        Safe("BulletInsert.Complete", () =>
        {
            if (__state == null || !__state.Valid || __instance.Weapon == null) return;
            bool after = __instance.Weapon.BulletInChamber;
            if (after == __state.Loaded) return;
            Emit(after ? "Ammo.Chamber.RoundLoadedObserved" : "Ammo.Chamber.RoundRemovedObserved", __instance,
                $"before={__state.Loaded}, after={after}, weapon={ObjectName(__instance.Weapon)}, " + __state.Context);
            ReloadReportChamber(__instance.Weapon, __state.Loaded, __state.Hand, "BulletInsert.OnTriggerEnter");
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Crossbow), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoCrossbow_Contact_Prefix(Crossbow __instance, Collider other, out AmmoSlotSnapshot __state)
    {
        var snapshot = new AmmoSlotSnapshot();
        Safe("Crossbow.Capture", () =>
        {
            snapshot.Loaded = __instance.charged;
            snapshot.ItemId = __instance.chargedArrow == null ? 0 : __instance.chargedArrow.GetInstanceID();
            snapshot.Context = AmmoContact(__instance, "OnTriggerEnter", other);
            snapshot.Hand = other != null ? ItemHand(other) : ItemHand(__instance);
            snapshot.Valid = true;
        });
        __state = snapshot;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Crossbow), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void AmmoCrossbow_Contact_Postfix(Crossbow __instance, AmmoSlotSnapshot __state)
    {
        Safe("Crossbow.Complete", () =>
        {
            if (__state == null || !__state.Valid) return;
            bool after = __instance.charged;
            int item = __instance.chargedArrow == null ? 0 : __instance.chargedArrow.GetInstanceID();
            if (after == __state.Loaded && item == __state.ItemId) return;
            string eventName = after && (!__state.Loaded || item != __state.ItemId)
                ? "Ammo.Crossbow.ArrowLoadedObserved" : "Ammo.Crossbow.SlotChangedObserved";
            if (Emit(eventName, __instance,
                $"chargedBefore={__state.Loaded}, chargedAfter={after}, arrowBeforeId={__state.ItemId}, " +
                $"arrowAfter={ObjectName(__instance.chargedArrow)}#{item}, " + __state.Context))
            {
                foreach (string hand in EventHands(__state.Hand))
                {
                    if (after && (!__state.Loaded || item != __state.ItemId))
                        _TrueGear.Play(hand + "LoadCrossbow");
                    else
                        _TrueGear.Play(hand + "CrossbowSlotChangedObserved");
                }
            }
        });
    }

    #endregion

    #region Item pickup and controller input

    private static readonly Dictionary<(int Scene, int Item), int> GrabOwnership = new();
    private static readonly Dictionary<(int Scene, int Item), (string Hand, float Time)> RecentItemHands = new();
    private static readonly Dictionary<int, int> ItemInputFrames = new();
    private sealed class ItemInputLatch
    {
        public int Item;
        public int HeldButtons;
    }
    private static readonly Dictionary<int, ItemInputLatch> ItemInputLatches = new();

    // Some InputBridge Up flags describe a released level, not a one-frame edge.
    // Latch each observed Down until its Up; prefer Down if both flags are true.
    // Bits 0..2 are presses, bits 3..5 are releases (trigger, button 1, button 2).
    private static int ItemInputEdges(ref int heldButtons, int down, int up)
    {
        int presses = down & ~heldButtons;
        int releases = up & heldButtons & ~down;
        heldButtons = (heldButtons | presses) & ~releases;
        return presses | (releases << 3);
    }

    private static int ItemHeldMask(Grabbable item)
    {
        if (item == null) return 0;
        int mask = 0;
        var holders = item.HeldByGrabbers;
        if (holders != null)
        {
            for (int i = 0; i < holders.Count; i++)
            {
                var holder = holders[i];
                if (holder == null) continue;
                if (holder.HandSide == ControllerHand.Left) mask |= 1;
                else if (holder.HandSide == ControllerHand.Right) mask |= 2;
            }
        }
        return mask;
    }

    private static string ItemMaskName(int mask) => mask switch
    {
        1 => "Left", 2 => "Right", 3 => "Left+Right", _ => "None"
    };

    private static Grabbable ItemGrabbable(Component source)
    {
        if (source == null) return null;
        if (source is Grabbable grab) return grab;
        if (source is GrabbableEvents events && events.grab != null) return events.grab;
        return source.GetComponentInParent<Grabbable>();
    }

    // Last ownership is kept briefly for an item that is consumed or released as
    // part of an interaction. The suffix distinguishes it from a current holder.
    private static string ItemHand(Component source)
    {
        if (source is Grabber grabber) return grabber.HandSide.ToString();
        Grabbable item = ItemGrabbable(source);
        if (item == null) return "Unknown";
        int mask = ItemHeldMask(item);
        if (mask != 0) return ItemMaskName(mask);
        var key = (item.gameObject.scene.handle, item.GetInstanceID());
        if (RecentItemHands.TryGetValue(key, out var last) && Time.realtimeSinceStartup - last.Time <= 2f)
            return last.Hand + "(recent)";
        return "None";
    }

    private static int CaptureItemOwnership(Grabbable item)
    {
        int before = -1;
        Safe("Item.CaptureOwnership", () =>
        {
            CheckScene();
            if (item == null) return;
            before = ItemHeldMask(item);
            if (GrabOwnership.Count >= 4096) GrabOwnership.Clear();
            // Do not overwrite a still-unreported transition if a parent call
            // changes its holder list before invoking addGrabber/removeGrabber.
            GrabOwnership.TryAdd((item.gameObject.scene.handle, item.GetInstanceID()), before);
        });
        return before;
    }

    private static void ReportItemOwnership(Grabbable item, int captured, string callback)
    {
        if (captured < 0 || item == null) return;
        var key = (item.gameObject.scene.handle, item.GetInstanceID());
        int before = GrabOwnership.TryGetValue(key, out int latest) ? latest : captured;
        int after = ItemHeldMask(item);
        GrabOwnership[key] = after;
        // Using the latest observed state also merges nested GrabItem/addGrabber
        // and DropItem/removeGrabber callbacks, without a time-based suppression.
        if (before == after) return;
        int added = after & ~before;
        int removed = before & ~after;
        if (RecentItemHands.Count >= 4096) RecentItemHands.Clear();
        RecentItemHands[key] = (ItemMaskName(after != 0 ? after : before), Time.realtimeSinceStartup);
        if (added != 0)
        {
            if (Emit(before == 0 ? "Item.PickedUp" : "Item.AdditionalHandGrabbed", item,
                $"hand={ItemMaskName(added)}; heldHands={ItemMaskName(after)}; twoHanded={after == 3}; path={SlotPath(item)}; callback={callback}"))
            {
                foreach (string hand in EventHands(ItemMaskName(added))) _TrueGear.Play(hand + "GrabItem");
            }
            if (before == 0) SlotsOnPickedUp(item, ItemMaskName(added));
        }
        if (removed != 0)
        {
            Emit(after == 0 ? "Item.Released" : "Item.HandReleased", item,
                $"hand={ItemMaskName(removed)}; remainingHands={ItemMaskName(after)}; snapped={item.SnapedToSnapZone}; path={SlotPath(item)}; callback={callback}; releaseReasonUnconfirmed=true");
        }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Grabbable), "GrabItem")]
    private static void Item_Grab_Prefix(Grabbable __instance, out int __state) => __state = CaptureItemOwnership(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(Grabbable), "GrabItem")]
    private static void Item_Grab_Postfix(Grabbable __instance, int __state)
    {
        Safe("Grabbable.GrabItem", () => ReportItemOwnership(__instance, __state, "GrabItem"));
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Grabbable), "addGrabber")]
    private static void Item_AddHolder_Prefix(Grabbable __instance, out int __state) => __state = CaptureItemOwnership(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(Grabbable), "addGrabber")]
    private static void Item_AddHolder_Postfix(Grabbable __instance, int __state)
    {
        Safe("Grabbable.addGrabber", () => ReportItemOwnership(__instance, __state, "addGrabber"));
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Grabbable), "removeGrabber")]
    private static void Item_RemoveHolder_Prefix(Grabbable __instance, out int __state) => __state = CaptureItemOwnership(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(Grabbable), "removeGrabber")]
    private static void Item_RemoveHolder_Postfix(Grabbable __instance, int __state)
    {
        Safe("Grabbable.removeGrabber", () => ReportItemOwnership(__instance, __state, "removeGrabber"));
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Grabbable), "DropItem", new Type[] { typeof(Grabber), typeof(bool), typeof(bool) })]
    private static void Item_DropFull_Prefix(Grabbable __instance, out int __state) => __state = CaptureItemOwnership(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(Grabbable), "DropItem", new Type[] { typeof(Grabber), typeof(bool), typeof(bool) })]
    private static void Item_DropFull_Postfix(Grabbable __instance, int __state)
    {
        Safe("Grabbable.DropItem.Full", () => ReportItemOwnership(__instance, __state, "DropItem(Grabber,bool,bool)"));
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Grabbable), "DropItem", new Type[] { typeof(Grabber) })]
    private static void Item_DropHand_Prefix(Grabbable __instance, out int __state) => __state = CaptureItemOwnership(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(Grabbable), "DropItem", new Type[] { typeof(Grabber) })]
    private static void Item_DropHand_Postfix(Grabbable __instance, int __state)
    {
        Safe("Grabbable.DropItem.Hand", () => ReportItemOwnership(__instance, __state, "DropItem(Grabber)"));
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Grabbable), "DropItem", new Type[] { typeof(bool), typeof(bool) })]
    private static void Item_DropAll_Prefix(Grabbable __instance, out int __state) => __state = CaptureItemOwnership(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(Grabbable), "DropItem", new Type[] { typeof(bool), typeof(bool) })]
    private static void Item_DropAll_Postfix(Grabbable __instance, int __state)
    {
        Safe("Grabbable.DropItem.All", () => ReportItemOwnership(__instance, __state, "DropItem(bool,bool)"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Grabbable), "GrabRemoteItem")]
    private static void Item_RemoteGrab_Postfix(Grabbable __instance, Grabber grabbedBy)
    {
        Safe("Grabbable.GrabRemoteItem", () =>
        {
            string hand = grabbedBy == null ? "Unknown" : grabbedBy.HandSide.ToString();
            Emit("Item.RemoteGrabRequested", __instance,
                $"hand={hand}; completionUnconfirmed=true", .1f);
        });
    }

    // These are latched controller observations, not successful reload/use actions.
    [HarmonyPrefix, HarmonyPatch(typeof(Grabber), "checkGrabbableEvents")]
    private static void Item_Input_Prefix(Grabber __instance)
    {
        Safe("Grabber.ItemInput", () =>
        {
            CheckScene();
            int id = __instance.GetInstanceID();
            if (!itemInputEvents.Value || __instance.HeldGrabbable == null || __instance.input == null)
            {
                ItemInputLatches.Remove(id);
                return;
            }
            int frame = Time.frameCount;
            if (ItemInputFrames.TryGetValue(id, out int previous) && previous == frame) return;
            if (ItemInputFrames.Count >= 64) ItemInputFrames.Clear();
            ItemInputFrames[id] = frame;
            var input = __instance.input;
            bool left = __instance.HandSide == ControllerHand.Left;
            if (!left && __instance.HandSide != ControllerHand.Right) return;
            var item = __instance.HeldGrabbable;
            int itemId = item.GetInstanceID();
            if (!ItemInputLatches.TryGetValue(id, out var latch) || latch.Item != itemId)
            {
                if (ItemInputLatches.Count >= 64) ItemInputLatches.Clear();
                latch = new ItemInputLatch { Item = itemId };
                ItemInputLatches[id] = latch;
            }
            int down = 0;
            int up = 0;
            if (left ? input.LeftTriggerDown : input.RightTriggerDown) down |= 1;
            if (left ? input.LeftTriggerUp : input.RightTriggerUp) up |= 1;
            if (left ? input.XButtonDown : input.AButtonDown) down |= 2;
            if (left ? input.XButtonUp : input.AButtonUp) up |= 2;
            if (left ? input.YButtonDown : input.BButtonDown) down |= 4;
            if (left ? input.YButtonUp : input.BButtonUp) up |= 4;
            int edges = ItemInputEdges(ref latch.HeldButtons, down, up);
            string details = $"hand={__instance.HandSide}; actionResultUnconfirmed=true";
            if ((edges & 1) != 0) Emit("Item.Input.TriggerDown", item, details);
            if ((edges & 8) != 0) Emit("Item.Input.TriggerUp", item, details);
            if ((edges & 2) != 0) Emit(left ? "Item.Input.XDown" : "Item.Input.ADown", item, details);
            if ((edges & 16) != 0) Emit(left ? "Item.Input.XUp" : "Item.Input.AUp", item, details);
            if ((edges & 4) != 0) Emit(left ? "Item.Input.YDown" : "Item.Input.BDown", item, details);
            if ((edges & 32) != 0) Emit(left ? "Item.Input.YUp" : "Item.Input.BUp", item, details);
        });
    }

    #endregion

    #region World buttons

    private sealed class InteractionScope
    {
        internal InteractionScope Parent;
        internal InteractionScope Root;
        internal int Hands;
        internal bool Closed;
    }

    [ThreadStatic] private static InteractionScope currentInteractionScope;

    private static InteractionScope InteractionBegin()
    {
        var scope = new InteractionScope { Parent = currentInteractionScope };
        scope.Root = currentInteractionScope?.Root ?? scope;
        currentInteractionScope = scope;
        return scope;
    }

    private static void InteractionEnd(InteractionScope scope)
    {
        if (scope == null || scope.Closed) return;
        scope.Closed = true;
        if (ReferenceEquals(currentInteractionScope, scope)) currentInteractionScope = scope.Parent;
    }

    // Successful item interactions retain their names at the Emit call site.
    // Only synchronous callbacks inside one physical button operation share
    // this mask; separate presses and interactions outside it remain distinct.
    private static bool InteractionFirst(string hand)
    {
        int mask = hand switch { "LeftHand" => 1, "RightHand" => 2, _ => 0 };
        if (mask == 0) return false;
        if (currentInteractionScope == null) return true;
        InteractionScope root = currentInteractionScope.Root;
        if ((root.Hands & mask) != 0) return false;
        root.Hands |= mask;
        return true;
    }

    private sealed class WorldButtonState
    {
        public bool Pressed;
        public string Hand = "Unknown";
        public string ContactHands = "None";
        public int FeedbackHands;
        public bool UnknownReported;
        public InteractionScope PressScope;
    }

    private static readonly Dictionary<int, WorldButtonState> WorldButtonStates = new();
    private static readonly Dictionary<int, Dictionary<int, Collider>> WorldButtonContactColliders = new();

    // Native Update sets clickingDown before invoking OnButtonDown/OnButtonUp.
    // Track the button, not individual collision callbacks: one hand may have many colliders.
    private static int WorldButtonEdge(ref bool pressed, bool down, bool nativePressed, bool accepted)
    {
        if (!accepted || nativePressed != down || pressed == down) return 0;
        pressed = down;
        return down ? 1 : -1;
    }

    private static int WorldButtonContactMask(Il2CppSystem.Collections.Generic.List<Grabber> grabbers)
    {
        int mask = 0;
        if (grabbers == null) return mask;
        for (int i = 0; i < grabbers.Count; i++)
        {
            Grabber grabber = grabbers[i];
            if (grabber == null) continue;
            if (grabber.HandSide == ControllerHand.Left) mask |= 1;
            else if (grabber.HandSide == ControllerHand.Right) mask |= 2;
        }
        return mask;
    }

    private static int WorldButtonColliderMask(Collider contact)
    {
        if (contact == null || !contact.enabled || !contact.gameObject.activeInHierarchy) return 0;
        int mask = 0;
        Grabber grabber = contact.GetComponentInParent<Grabber>();
        if (grabber != null)
        {
            if (grabber.HandSide == ControllerHand.Left) mask |= 1;
            else if (grabber.HandSide == ControllerHand.Right) mask |= 2;
        }
        // A held object's collider can press a physics button too. Only use
        // its current holders; recent ownership is not evidence of contact.
        Grabbable item = ItemGrabbable(contact);
        if (item != null) mask |= ItemHeldMask(item);
        return mask;
    }

    private static void WorldButtonTrackContact(Component source, Collider contact, bool entering)
    {
        if (source == null || contact == null) return;
        CheckScene();
        int id = source.GetInstanceID();
        if (!WorldButtonContactColliders.TryGetValue(id, out var contacts))
        {
            if (!entering || WorldButtonContactColliders.Count >= 2048) return;
            WorldButtonContactColliders[id] = contacts = new Dictionary<int, Collider>();
        }
        if (entering) contacts[contact.GetInstanceID()] = contact;
        else contacts.Remove(contact.GetInstanceID());
        if (contacts.Count == 0) WorldButtonContactColliders.Remove(id);
    }

    private static int WorldButtonResolveHands(Component source, Il2CppSystem.Collections.Generic.List<Grabber> grabbers)
    {
        int mask = WorldButtonContactMask(grabbers);
        int id = source.GetInstanceID();
        if (WorldButtonContactColliders.TryGetValue(id, out var contacts))
        {
            foreach (var contact in contacts.ToArray())
            {
                Collider collider = contact.Value;
                if (collider == null || !collider.enabled || !collider.gameObject.activeInHierarchy)
                    contacts.Remove(contact.Key);
                else
                    mask |= WorldButtonColliderMask(collider);
            }
            if (contacts.Count == 0) WorldButtonContactColliders.Remove(id);
        }
        if (mask == 0)
        {
            // Native Button.OnButtonDown uses a 0.1m overlap for controller
            // feedback. Resolve actual collider ancestry rather than guessing
            // left/right from where the button is relative to the player.
            foreach (Collider contact in Physics.OverlapSphere(source.transform.position, .1f,
                -1, QueryTriggerInteraction.Collide))
                mask |= WorldButtonColliderMask(contact);
        }
        return mask;
    }

    private static void WorldButtonRecoverContact(Component source, bool nativePressed,
        Il2CppSystem.Collections.Generic.List<Grabber> grabbers, string kind, string extra = "")
    {
        if (source == null || !nativePressed) return;
        if (!WorldButtonStates.TryGetValue(source.GetInstanceID(), out var state) || !state.Pressed) return;
        // Acceptance was established when this physical press began. Its
        // native click cooldown must not block identifying a late contact.
        WorldButtonTransition(source, true, true, true, grabbers, kind, extra + "; callback=ContactEnter");
    }

    private static string WorldButtonHand(int mask) => mask == 1 ? "Left" : mask == 2 ? "Right" : mask == 3 ? "Left+Right" : "Unknown";
    private static string WorldButtonContacts(int mask) => mask == 3 ? "Both" : mask == 1 ? "Left" : mask == 2 ? "Right" : "None";

    private static void WorldButtonTransition(Component source, bool down, bool nativePressed, bool accepted,
        Il2CppSystem.Collections.Generic.List<Grabber> grabbers, string kind, string extra = "")
    {
        if (source == null) return;
        CheckScene();
        int id = source.GetInstanceID();
        if (!WorldButtonStates.TryGetValue(id, out WorldButtonState state))
        {
            // An initialization OnButtonUp is not a user release.
            if (!down || !nativePressed || !accepted) return;
            if (WorldButtonStates.Count >= 2048)
            {
                foreach (int released in WorldButtonStates.Where(pair => !pair.Value.Pressed).Select(pair => pair.Key).ToArray())
                    WorldButtonStates.Remove(released);
                if (WorldButtonStates.Count >= 2048) return;
            }
            WorldButtonStates[id] = state = new WorldButtonState();
        }
        int edge = WorldButtonEdge(ref state.Pressed, down, nativePressed, accepted);
        int feedbackMask = 0;
        if (edge > 0)
        {
            state.FeedbackHands = 0;
            state.UnknownReported = false;
            state.PressScope = currentInteractionScope?.Root;
            int mask = WorldButtonResolveHands(source, grabbers);
            state.Hand = WorldButtonHand(mask);
            state.ContactHands = WorldButtonContacts(mask);
            feedbackMask = mask;
        }
        else if (edge == 0)
        {
            if (!down || !nativePressed || !accepted || !state.Pressed) return;
            int mask = WorldButtonResolveHands(source, grabbers);
            // A successful nested item callback may already have identified
            // and played a hand that the button itself could not identify.
            state.FeedbackHands |= state.PressScope?.Hands ?? 0;
            feedbackMask = mask & ~state.FeedbackHands;
            state.Hand = WorldButtonHand(mask | state.FeedbackHands);
            state.ContactHands = WorldButtonContacts(mask | state.FeedbackHands);
            if (feedbackMask == 0) return;
        }
        else state.PressScope = null;
        if (Emit(edge > 0 ? "Interaction.Button.Pressed" : edge < 0 ? "Interaction.Button.Released" : "Interaction.Button.HandResolved", source,
            $"kind={kind}; button={ObjectName(source)}; hand={state.Hand}; contactHandsAtPress={state.ContactHands}; " +
            $"handSource=NativeGrabbers+ContactColliders+NearbyPhysics; position={Position(source.transform.position)}; path={SlotPath(source)}{extra}"))
        {
            if (edge >= 0)
            {
                foreach (string hand in EventHands(WorldButtonHand(feedbackMask)))
                {
                    int handMask = hand == "LeftHand" ? 1 : 2;
                    if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
                    state.FeedbackHands |= handMask;
                }
                if (feedbackMask == 0 && !state.UnknownReported)
                {
                    state.UnknownReported = true;
                    Logger.LogInfo($"[Button] {ObjectName(source)} pressed, but no contacting hand was identified; waiting for contact.");
                }
            }
        }
    }

    private static bool WorldButtonDownAccepted(BNG.Button button)
    {
        if (button == null || !button.isActiveAndEnabled) return false;
        if (button.checkAngle)
        {
            Transform head = button.playerHead;
            if (head == null || Vector3.Angle(head.forward, button.transform.position - head.position) >= button.maxAngle)
                return false;
        }
        return !button.DelayNextClick || button.ReadyToDOClick;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(BNG.Button), "OnButtonDown")]
    private static void Interaction_Button_Down_Prefix(BNG.Button __instance, out InteractionScope __state)
    {
        __state = InteractionBegin();
        Safe("Interaction.Button.Down", () => WorldButtonTransition(__instance, true, __instance.clickingDown,
            WorldButtonDownAccepted(__instance), __instance.grabbers, "World"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(BNG.Button), "OnButtonDown")]
    private static void Interaction_Button_Down_Postfix(InteractionScope __state) => InteractionEnd(__state);

    [HarmonyFinalizer, HarmonyPatch(typeof(BNG.Button), "OnButtonDown")]
    private static void Interaction_Button_Down_Finalizer(InteractionScope __state) => InteractionEnd(__state);

    [HarmonyPrefix, HarmonyPatch(typeof(BNG.Button), "OnButtonUp")]
    private static void Interaction_Button_Up_Prefix(BNG.Button __instance)
        => Safe("Interaction.Button.Up", () => WorldButtonTransition(__instance, false, __instance.clickingDown,
            true, __instance.grabbers, "World"));

    [HarmonyPrefix, HarmonyPatch(typeof(SafeButton), "OnButtonDown")]
    private static void Interaction_SafeButton_Down_Prefix(SafeButton __instance, out InteractionScope __state)
    {
        __state = InteractionBegin();
        Safe("Interaction.SafeButton.Down", () => WorldButtonTransition(__instance, true, __instance.clickingDown,
            __instance.isActiveAndEnabled, __instance.grabbers, "SafeKeypad", $"; buttonNumber={__instance.ButtonNumber}"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(SafeButton), "OnButtonDown")]
    private static void Interaction_SafeButton_Down_Postfix(InteractionScope __state) => InteractionEnd(__state);

    [HarmonyFinalizer, HarmonyPatch(typeof(SafeButton), "OnButtonDown")]
    private static void Interaction_SafeButton_Down_Finalizer(InteractionScope __state) => InteractionEnd(__state);

    [HarmonyPrefix, HarmonyPatch(typeof(SafeButton), "OnButtonUp")]
    private static void Interaction_SafeButton_Up_Prefix(SafeButton __instance)
        => Safe("Interaction.SafeButton.Up", () => WorldButtonTransition(__instance, false, __instance.clickingDown,
            true, __instance.grabbers, "SafeKeypad", $"; buttonNumber={__instance.ButtonNumber}"));

    [HarmonyPostfix, HarmonyPatch(typeof(BNG.Button), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void Interaction_Button_Enter_Postfix(BNG.Button __instance, Collider __0)
    {
        Safe("Interaction.Button.ContactEnter", () =>
        {
            WorldButtonTrackContact(__instance, __0, true);
            WorldButtonRecoverContact(__instance, __instance.clickingDown, __instance.grabbers, "World");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(BNG.Button), "OnTriggerExit", new Type[] { typeof(Collider) })]
    private static void Interaction_Button_Exit_Postfix(BNG.Button __instance, Collider __0)
        => Safe("Interaction.Button.ContactExit", () => WorldButtonTrackContact(__instance, __0, false));

    [HarmonyPostfix, HarmonyPatch(typeof(SafeButton), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void Interaction_SafeButton_Enter_Postfix(SafeButton __instance, Collider __0)
    {
        Safe("Interaction.SafeButton.ContactEnter", () =>
        {
            WorldButtonTrackContact(__instance, __0, true);
            WorldButtonRecoverContact(__instance, __instance.clickingDown, __instance.grabbers, "SafeKeypad",
                $"; buttonNumber={__instance.ButtonNumber}");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(SafeButton), "OnTriggerExit", new Type[] { typeof(Collider) })]
    private static void Interaction_SafeButton_Exit_Postfix(SafeButton __instance, Collider __0)
        => Safe("Interaction.SafeButton.ContactExit", () => WorldButtonTrackContact(__instance, __0, false));

    #endregion

    #region Physical body slot locations

    private sealed class BodySlotInfo
    {
        public string Location;
        public string SlotKey;
        public string PositionSource;
    }

    private static readonly Dictionary<int, (BodySlotInfo Info, float Until)> BodySlotCache = new();
    private static InventorySwapForLeftHanded bodyInventory;
    private static RaidLootTransitionNew bodyHolsters;
    private static float nextBodyLookup;

    private static string BodyFullPath(Transform source)
    {
        string path = source.name;
        for (int i = 0; i < 32 && source.parent != null; i++)
        {
            source = source.parent;
            path = source.name + "/" + path;
        }
        return path;
    }

    private static BodySlotInfo BodyInfo(string location, string key, string evidence) =>
        new() { Location = location, SlotKey = key, PositionSource = evidence };

    // Side comes from the actual body-layout frame, so handedness swaps and
    // holster calibration do not turn a weapon name into a fixed body location.
    private static string BodySide(float x) => x < -.035f ? "Left" : x > .035f ? "Right" : "Center";

    private static string BodyPhysicalLocation(float x, float y, float z, string family)
    {
        string side = BodySide(x);
        if (family == "Back") return "Back";
        if (family == "Shoulder") return side == "Center" ? "UpperBack" : side + "Shoulder";
        if (family == "Hip")
        {
            if (y > .28f) return side == "Center" ? "Chest" : side + "Chest";
            return side == "Center" ? (z < -.1f ? "LowerBack" : "FrontWaist") : side + "Hip";
        }
        if (family == "Chest") return side == "Center" ? "Chest" : side + "Chest";
        if (family == "Waist") return side == "Center" ? "FrontWaist" : side + "Waist";
        if (z < -.15f) return y > .45f ? (side == "Center" ? "UpperBack" : side + "Shoulder") : "Back";
        if (y > .28f) return side == "Center" ? "Chest" : side + "Chest";
        return side == "Center" ? "FrontWaist" : side + "Hip";
    }

    private static bool BodyInGroup(SnapZone slot, Il2CppSystem.Collections.Generic.List<SnapZone> group)
    {
        if (group == null) return false;
        for (int i = 0; i < group.Count; i++)
        {
            var member = group[i];
            if (member != null && member == slot) return true;
        }
        return false;
    }

    private static bool BodyUnder(SnapZone slot, GameObject anchor) =>
        anchor != null && (slot.transform == anchor.transform || slot.transform.IsChildOf(anchor.transform));

    private static BodySlotInfo BodySlot(SnapZone slot)
    {
        if (slot == null) return null;
        int id = slot.GetInstanceID();
        float now = Time.realtimeSinceStartup;
        if (BodySlotCache.TryGetValue(id, out var cached) && now < cached.Until) return cached.Info;
        var info = BodyReadSlot(slot);
        if (BodySlotCache.Count > 2048) BodySlotCache.Clear();
        BodySlotCache[id] = (info, now + .5f);
        return info;
    }

    private static BodySlotInfo BodyReadSlot(SnapZone slot)
    {
        string path = BodyFullPath(slot.transform);
        string lower = path.ToLowerInvariant();
        // Internal backpack slots keep their container identity while the pack
        // moves from the back to a hand. Belt ammunition names also start with
        // 'BackpackSlot', so match the complete container layout instead.
        var pack = Regex.Match(path, @"(?:^|/)Backpack(?:\(Clone\))?(?: \(\d+\))?/Inventory/(Page\d+)/(Slot\d+)$", RegexOptions.IgnoreCase);
        if (pack.Success)
            return BodyInfo("Backpack", "Backpack." + pack.Groups[1].Value + "." + pack.Groups[2].Value, "BackpackContainerHierarchy");
        var packPage = Regex.Match(path, @"(?:^|/)(Page\d+)/(Slot\d+)$", RegexOptions.IgnoreCase);
        if (packPage.Success && (slot.GetComponentInParent<RaidBackpackTransition>() != null ||
                                 slot.GetComponentInParent<BackpackAutoSorting>() != null))
            return BodyInfo("Backpack", "Backpack." + packPage.Groups[1].Value + "." + packPage.Groups[2].Value, "BackpackComponent+PageHierarchy");

        bool playerRoot = slot.GetComponentInParent<BNGPlayerController>() != null || lower.Contains("playeradvanced");
        if (!playerRoot) return null;
        // Real body mounts have both SnapZone and Grabbable on the same object.
        // Only a containing item above the slot makes it an item-internal socket.
        Grabbable portable = slot.transform.parent != null
            ? slot.transform.parent.GetComponentInParent<Grabbable>() : null;
        // A weapon's magazine socket, bottle cap, or grenade pin is not a body
        // storage slot merely because the item is currently parented to a hand.
        if (lower.Contains("lowerarm_l") || lower.Contains("leftforearm"))
            return portable == null || portable.GetComponent<ArmPouch>() != null || portable.GetComponent<MedKit>() != null
                ? BodyInfo("LeftForearm", "LeftForearm." + idSuffix(slot), "ArmBoneHierarchy") : null;
        if (lower.Contains("lowerarm_r") || lower.Contains("rightforearm"))
            return portable == null || portable.GetComponent<ArmPouch>() != null || portable.GetComponent<MedKit>() != null
                ? BodyInfo("RightForearm", "RightForearm." + idSuffix(slot), "ArmBoneHierarchy") : null;
        if (portable == null && lower.Contains("centereyeanchor") && slot.name.Equals("HolsterFilter", StringComparison.OrdinalIgnoreCase))
            return BodyInfo("Face", "Face.Filter", "HeadAnchorHierarchy");
        if (portable == null && lower.Contains("centereyeanchor") && slot.name.Equals("HolsterHead", StringComparison.OrdinalIgnoreCase))
            return BodyInfo("Head", "Head.Equipment", "HeadAnchorHierarchy");
        if (lower.Contains("/grabber/")) return null;
        // Once a gun or bottle is holstered, its own magazine/cap sockets also
        // sit below the body hierarchy. They remain item-interaction sockets.
        if (portable != null) return null;

        bool inventory = lower.Contains("/beltslots/") || lower.Contains("/inventorytop/") ||
                         lower.Contains("/weaponholsters/") || lower.Contains("/inventory/inventory/");
        if (!inventory) return null;

        if (Time.realtimeSinceStartup >= nextBodyLookup)
        {
            nextBodyLookup = Time.realtimeSinceStartup + 3f;
            if (bodyInventory == null) bodyInventory = UnityEngine.Object.FindObjectOfType<InventorySwapForLeftHanded>();
            if (bodyHolsters == null) bodyHolsters = UnityEngine.Object.FindObjectOfType<RaidLootTransitionNew>();
        }
        Transform frame = bodyInventory != null && bodyInventory.BeltSlots != null ? bodyInventory.BeltSlots.transform : null;
        if (frame == null)
        {
            var current = slot.transform.parent;
            Transform inventoryFrame = null;
            for (int i = 0; current != null && i < 24; i++, current = current.parent)
            {
                if (current.name.Equals("BeltSlots", StringComparison.OrdinalIgnoreCase)) { frame = current; break; }
                if (current.name.Equals("Inventory", StringComparison.OrdinalIgnoreCase) ||
                    current.name.Equals("InventoryTop", StringComparison.OrdinalIgnoreCase)) inventoryFrame = current;
            }
            if (frame == null) frame = inventoryFrame;
        }
        if (frame == null)
        {
            // InventoryTop and belt layouts share the player's body root.
            var controller = slot.GetComponentInParent<BNGPlayerController>();
            if (controller != null) frame = controller.transform;
        }
        if (frame == null) return BodyInfo("Body", "Body." + idSuffix(slot), "UnresolvedBodyFrame");
        Vector3 offset = slot.transform.position - frame.position;
        Vector3 local = Quaternion.Inverse(Quaternion.Euler(0f, frame.eulerAngles.y, 0f)) * offset;

        string family = "";
        string evidence = "BodyLayoutCoordinates";
        if (bodyHolsters != null && BodyInGroup(slot, bodyHolsters.HipHolsters)) { family = "Hip"; evidence = "GameHipHolsters+BodyLayoutCoordinates"; }
        else if (bodyHolsters != null && BodyInGroup(slot, bodyHolsters.ShoulderHolsters)) { family = "Shoulder"; evidence = "GameShoulderHolsters+BodyLayoutCoordinates"; }
        else if (bodyInventory != null && BodyUnder(slot, bodyInventory.BackpackSlot)) { family = "Back"; evidence = "GameBackpackMount"; }
        else if (lower.Contains("/ammunition/")) { family = "Waist"; evidence = "BodyAmmunitionLayout+Coordinates"; }
        else if (slot.name == "BookHolster" || slot.name == "FlashlightHolster") { family = "Chest"; evidence = "SceneChestLayout+Coordinates"; }
        else if (slot.name == "PistolHolster" || slot.name == "KnifeHolster") { family = "Hip"; evidence = "SceneHipLayout+Coordinates"; }
        else if (slot.name == "HeavyWeaponHolster") { family = "Shoulder"; evidence = "SceneShoulderLayout+Coordinates"; }
        else if (slot.name == "BackpackHolster" || slot.name == "ArtContainerHolster") { family = "Back"; evidence = "SceneBackLayout"; }

        // The two central magazine pockets form one front-waist mount. Their
        // layout is asymmetric, so a generic x threshold splits this pair.
        bool frontMagazinePocket = family == "Waist" &&
            Regex.IsMatch(slot.name, @"^BackpackSlot10[34]$", RegexOptions.IgnoreCase);
        string location = frontMagazinePocket ? "FrontWaist" :
            BodyPhysicalLocation(local.x, local.y, local.z, family);
        if (frontMagazinePocket) evidence = "BodyFrontMagazinePocketPair";
        string overrides = bodySlotOverrides?.Value ?? "";
        foreach (string entry in overrides.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] pair = entry.Split('=', 2);
            if (pair.Length == 2 && (path.EndsWith(pair[0].Trim(), StringComparison.OrdinalIgnoreCase) || slot.name.Equals(pair[0].Trim(), StringComparison.OrdinalIgnoreCase)) &&
                Regex.IsMatch(pair[1].Trim(), @"^[A-Za-z][A-Za-z0-9_.]*$"))
            { location = pair[1].Trim(); evidence = "ConfiguredBodyLocation"; break; }
        }
        var pocket = Regex.Match(slot.name, @"^BackpackSlot10([1-6])$", RegexOptions.IgnoreCase);
        string key = pocket.Success ? location + ".Pocket" + pocket.Groups[1].Value : location + "." + idSuffix(slot);
        return BodyInfo(location, key, evidence);
    }

    private static string idSuffix(SnapZone slot) => "Slot" + slot.GetInstanceID();

    #endregion

    #region Storage insertion and removal

    private sealed class SlotsItem
    {
        internal Grabbable Item;
        internal int Id;
        internal string Name = "empty";
        internal string Label => Id == 0 ? "empty" : Name + "#" + Id;
    }

    private sealed class SlotsRecord
    {
        internal SnapZone Slot;
        internal BodySlotInfo Info;
        internal (int Scene, int Id) Key;
        internal SlotsItem Known = new();
        internal bool HasBaseline;
        internal bool Initializing;
        internal int Depth;
        internal int TouchedFrame;
        internal string Operation;
        internal string Hand = "Unknown";
    }

    private sealed class SlotsFrame
    {
        internal SlotsRecord Record;
        internal bool Active;
    }

    private sealed class SlotsOrigin
    {
        internal SlotsRecord Record;
        internal SlotsItem Item;
        internal bool Present;
        internal string PickupHand = "Unknown";
        internal int TouchedFrame;
    }

    private sealed class SlotsPendingTake
    {
        internal SlotsRecord Record;
        internal BodySlotInfo Info;
        internal SlotsItem Item;
        internal string After;
        internal string Callback;
        internal int CreatedFrame;
        internal bool Emitted;
    }

    private const int SlotsCacheLimit = 1024;
    private static readonly Dictionary<(int Scene, int Id), SlotsRecord> SlotsRecords = new();
    private static readonly Dictionary<(int Scene, int Item), SlotsOrigin> SlotsOrigins = new();
    private static readonly List<SlotsPendingTake> SlotsPendingTakes = new();
    private static int SlotsScene = int.MinValue;
    private static int SlotsLastFlushFrame = -1;

    private static bool SlotsKnownHand(string hand) =>
        !string.IsNullOrEmpty(hand) && hand != "Unknown" && hand != "None";

    private static string SlotsHand(string hand) => SlotsKnownHand(hand) ? hand : "Unknown";

    private static void SlotsCheckScene()
    {
        int scene = SceneManager.GetActiveScene().handle;
        if (SlotsScene == scene) return;
        // These pending entries came from completed occupancy transitions, not
        // scene teardown. Preserve them even if no further slot Update occurs.
        foreach (var pending in SlotsPendingTakes.ToArray())
            if (!pending.Emitted) SlotsEmitTake(pending, "Unknown");
        SlotsScene = scene;
        SlotsRecords.Clear();
        SlotsOrigins.Clear();
        SlotsPendingTakes.Clear();
        SlotsLastFlushFrame = -1;
    }

    private static SlotsItem SlotsRead(SnapZone slot)
    {
        Grabbable item = slot.HeldItem;
        return item == null ? new SlotsItem() : new SlotsItem
        {
            Item = item, Id = item.GetInstanceID(), Name = ObjectName(item)
        };
    }

    private static bool SlotsCurrent(SlotsRecord record) =>
        record != null && SlotsRecords.TryGetValue(record.Key, out var current) && ReferenceEquals(current, record);

    private static void SlotsRememberOccupant(SlotsRecord record, SlotsItem item)
    {
        if (item.Id == 0) return;
        var key = (SlotsScene, item.Id);
        if (SlotsOrigins.TryGetValue(key, out var origin) && ReferenceEquals(origin.Record, record))
        {
            if (!origin.Present) origin.PickupHand = "Unknown";
            origin.Item = item;
            origin.Present = true;
            origin.TouchedFrame = Time.frameCount;
            return;
        }
        if (SlotsOrigins.Count >= SlotsCacheLimit && !SlotsOrigins.ContainsKey(key))
        {
            var oldest = SlotsOrigins.OrderBy(pair => pair.Value.TouchedFrame).First();
            SlotsOrigins.Remove(oldest.Key);
        }
        SlotsOrigins[key] = new SlotsOrigin
        {
            Record = record, Item = item, Present = true, TouchedFrame = Time.frameCount
        };
    }

    private static void SlotsBaseline(SlotsRecord record, SlotsItem item)
    {
        if (record.Known.Id != 0 && record.Known.Id != item.Id &&
            SlotsOrigins.TryGetValue((SlotsScene, record.Known.Id), out var old) && ReferenceEquals(old.Record, record))
            SlotsOrigins.Remove((SlotsScene, record.Known.Id));
        record.Known = item;
        record.HasBaseline = true;
        SlotsRememberOccupant(record, item);
    }

    private static void SlotsEmitTake(SlotsPendingTake pending, string hand)
    {
        if (pending.Emitted) return;
        pending.Emitted = true;
        hand = SlotsHand(hand);
        var info = pending.Info;
        if (Emit("Inventory.TakeOut", pending.Record.Slot,
            $"item={pending.Item.Name}; instanceId={pending.Item.Id}; from={info.Location}/{info.SlotKey}; " +
            $"to={(SlotsKnownHand(hand) ? "Hand." + hand : "outside-slot")}; bodylocation={info.Location}; " +
            $"slotKey={info.SlotKey}; positionSource={info.PositionSource}; hand={hand}; " +
            $"slotBefore={pending.Item.Label}; slotAfter={pending.After}; callback={pending.Callback}",
            minInterval: 0f, sourceLabel: info.Location))
        {
            _TrueGear.Play(info.Location + "TakeOutItem");
        }
    }

    // Hold an unknown hand only until the next frame, so the immediately following
    // Item.PickedUp callback can enrich the same action. Deduplication uses state,
    // never a time interval. PlayerBase.Update also flushes inactive slot records.
    private static void SlotsFlushPending(bool force = false)
    {
        SlotsCheckScene();
        int frame = Time.frameCount;
        if (!force && frame == SlotsLastFlushFrame) return;
        SlotsLastFlushFrame = frame;
        foreach (var pending in SlotsPendingTakes.ToArray())
            if (!pending.Emitted && (force || pending.CreatedFrame < frame))
                SlotsEmitTake(pending, "Unknown");
        SlotsPendingTakes.RemoveAll(pending => pending.Emitted);
    }

    private static void SlotsForget(SlotsRecord record)
    {
        // A prior completed business transition remains real even if the slot
        // is subsequently disabled. The disable's own field clearing is silent.
        foreach (var pending in SlotsPendingTakes.ToArray())
            if (ReferenceEquals(pending.Record, record)) SlotsEmitTake(pending, "Unknown");
        SlotsPendingTakes.RemoveAll(pending => pending.Emitted);
        foreach (var pair in SlotsOrigins.Where(pair => ReferenceEquals(pair.Value.Record, record)).ToArray())
            SlotsOrigins.Remove(pair.Key);
        SlotsRecords.Remove(record.Key);
        record.HasBaseline = false;
    }

    private static SlotsRecord SlotsGet(SnapZone slot)
    {
        SlotsCheckScene();
        var key = (SlotsScene, slot.GetInstanceID());
        BodySlotInfo info = BodySlot(slot);
        if (info == null)
        {
            if (SlotsRecords.TryGetValue(key, out var old)) SlotsForget(old);
            return null;
        }
        if (!SlotsRecords.TryGetValue(key, out var record))
        {
            if (SlotsRecords.Count >= SlotsCacheLimit)
            {
                var oldest = SlotsRecords.Values.Where(value => value.Depth == 0)
                    .OrderBy(value => value.TouchedFrame).FirstOrDefault();
                if (oldest == null) return null;
                SlotsForget(oldest);
            }
            record = new SlotsRecord { Slot = slot, Key = key };
            SlotsRecords.Add(key, record);
        }
        record.Info = info;
        record.TouchedFrame = Time.frameCount;
        return record;
    }

    private static void SlotsReconcile(SlotsRecord record, SlotsItem after, string callback, string hand)
    {
        if (!record.HasBaseline)
        {
            SlotsBaseline(record, after);
            return;
        }
        SlotsItem before = record.Known;
        if (before.Id == after.Id)
        {
            record.Known = after;
            SlotsRememberOccupant(record, after);
            return;
        }

        // Commit first. Re-entrant callbacks and polling see the new baseline.
        record.Known = after;
        if (before.Id != 0)
        {
            string takeHand = SlotsHand(hand);
            var originKey = (SlotsScene, before.Id);
            if (SlotsOrigins.TryGetValue(originKey, out var origin) && ReferenceEquals(origin.Record, record))
            {
                if (!SlotsKnownHand(takeHand)) takeHand = SlotsHand(origin.PickupHand);
                origin.Present = false;
                origin.TouchedFrame = Time.frameCount;
            }
            if (!SlotsKnownHand(takeHand) && before.Item != null && before.Item.BeingHeld)
                takeHand = SlotsHand(HandOf(before.Item));
            var pending = new SlotsPendingTake
            {
                Record = record, Info = record.Info, Item = before, After = after.Label,
                Callback = callback, CreatedFrame = Time.frameCount
            };
            if (SlotsKnownHand(takeHand)) SlotsEmitTake(pending, takeHand);
            else
            {
                if (SlotsPendingTakes.Count >= SlotsCacheLimit) SlotsFlushPending(force: true);
                SlotsPendingTakes.Add(pending);
            }
        }
        if (after.Id != 0)
        {
            // Keep a rapid swap's removal before its insertion in the log.
            foreach (var pending in SlotsPendingTakes.ToArray())
                if (ReferenceEquals(pending.Record, record)) SlotsEmitTake(pending, hand);
            SlotsPendingTakes.RemoveAll(pending => pending.Emitted);
            string putHand = SlotsKnownHand(hand) ? hand : SlotsHand(ItemHand(after.Item));
            var info = record.Info;
            if (Emit("Inventory.PutIn", record.Slot,
                $"item={after.Name}; instanceId={after.Id}; from={(SlotsKnownHand(putHand) ? "Hand." + putHand : "outside-slot")}; " +
                $"to={info.Location}/{info.SlotKey}; bodylocation={info.Location}; slotKey={info.SlotKey}; " +
                $"positionSource={info.PositionSource}; hand={putHand}; slotBefore={before.Label}; " +
                $"slotAfter={after.Label}; callback={callback}", minInterval: 0f, sourceLabel: info.Location))
            {
                if (SlotsKnownHand(putHand))
                    _TrueGear.Play(info.Location + "PutInItem");
                else
                    _TrueGear.Play(info.Location + "ItemInsertedObserved");
            }
            SlotsRememberOccupant(record, after);
        }
    }

    private static SlotsFrame SlotsBegin(SnapZone slot, string callback, string hand = "Unknown", bool initializing = false)
    {
        var frame = new SlotsFrame();
        Safe("Slots.Begin." + callback, () =>
        {
            if (!inventoryEvents.Value) return;
            // Business actions need current body coordinates even while the
            // regular slot polling reuses its short-lived classification cache.
            BodySlotCache.Remove(slot.GetInstanceID());
            SlotsRecord record = SlotsGet(slot);
            if (record == null) return;
            if (initializing) record.Initializing = true;
            if (record.Depth == 0)
            {
                SlotsItem before = SlotsRead(slot);
                if (record.Initializing || !record.HasBaseline) SlotsBaseline(record, before);
                else SlotsReconcile(record, before, "Before." + callback, "Unknown");
                record.Operation = callback;
                record.Hand = SlotsHand(hand);
            }
            else if (SlotsKnownHand(hand)) record.Hand = hand;
            record.Depth++;
            frame.Record = record;
            frame.Active = true;
        });
        return frame;
    }

    private static void SlotsEnd(SlotsFrame frame)
    {
        Safe("Slots.End", () =>
        {
            if (frame == null || !frame.Active) return;
            frame.Active = false;
            SlotsRecord record = frame.Record;
            if (record.Depth > 0) record.Depth--;
            if (!SlotsCurrent(record) || record.Depth != 0) return;
            SlotsItem after = SlotsRead(record.Slot);
            if (record.Initializing) SlotsBaseline(record, after);
            else SlotsReconcile(record, after, record.Operation, record.Hand);
            record.Initializing = false;
            record.Hand = "Unknown";
        });
    }

    // Called by the shared item-grab logger after it identifies the new holder.
    private static void SlotsOnPickedUp(Grabbable item, string hand)
    {
        Safe("Slots.OnPickedUp", () =>
        {
            if (!inventoryEvents.Value || item == null) return;
            SlotsCheckScene();
            int itemId = item.GetInstanceID();
            foreach (var pending in SlotsPendingTakes.ToArray())
                if (pending.Item.Id == itemId) SlotsEmitTake(pending, hand);
            SlotsPendingTakes.RemoveAll(pending => pending.Emitted);
            if (!SlotsOrigins.TryGetValue((SlotsScene, itemId), out var origin) || !origin.Present) return;
            origin.PickupHand = SlotsHand(hand);
            origin.TouchedFrame = Time.frameCount;
            SlotsRecord record = origin.Record;
            if (!SlotsCurrent(record) || record.Slot == null || record.Initializing || record.Depth != 0) return;
            // A direct item grab may clear the slot before or after this callback.
            // Only the actual HeldItem change constitutes a slot transition.
            SlotsReconcile(record, SlotsRead(record.Slot), "Item.PickedUp", hand);
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(SnapZone), "Start")]
    private static void Slots_Start_Prefix(SnapZone __instance, out SlotsFrame __state) =>
        __state = SlotsBegin(__instance, "Start", initializing: true);

    [HarmonyPostfix, HarmonyPatch(typeof(SnapZone), "Start")]
    private static void Slots_Start_Postfix(SlotsFrame __state) => SlotsEnd(__state);

    [HarmonyPrefix, HarmonyPatch(typeof(SnapZone), "GrabGrabbable")]
    private static void Slots_GrabGrabbable_Prefix(SnapZone __instance, out SlotsFrame __state) =>
        __state = SlotsBegin(__instance, "GrabGrabbable");

    [HarmonyPostfix, HarmonyPatch(typeof(SnapZone), "GrabGrabbable")]
    private static void Slots_GrabGrabbable_Postfix(SlotsFrame __state) => SlotsEnd(__state);

    [HarmonyPrefix, HarmonyPatch(typeof(SnapZone), "GrabEquipped")]
    private static void Slots_GrabEquipped_Prefix(SnapZone __instance, Grabber grabber, out SlotsFrame __state)
    {
        string hand = "Unknown";
        Safe("Slots.GrabEquipped.Hand", () => { if (grabber != null) hand = grabber.HandSide.ToString(); });
        __state = SlotsBegin(__instance, "GrabEquipped", hand);
    }

    [HarmonyPostfix, HarmonyPatch(typeof(SnapZone), "GrabEquipped")]
    private static void Slots_GrabEquipped_Postfix(SlotsFrame __state) => SlotsEnd(__state);

    [HarmonyPrefix, HarmonyPatch(typeof(SnapZone), "ReleaseAll")]
    private static void Slots_ReleaseAll_Prefix(SnapZone __instance, out SlotsFrame __state) =>
        __state = SlotsBegin(__instance, "ReleaseAll");

    [HarmonyPostfix, HarmonyPatch(typeof(SnapZone), "ReleaseAll")]
    private static void Slots_ReleaseAll_Postfix(SlotsFrame __state) => SlotsEnd(__state);

    [HarmonyPostfix, HarmonyPatch(typeof(SnapZone), "Update")]
    private static void Slots_Update_Postfix(SnapZone __instance)
    {
        Safe("Slots.Update", () =>
        {
            if (!inventoryEvents.Value) return;
            SlotsFlushPending();
            if (!Sample(__instance, "Slots.Occupancy", .05f)) return;
            SlotsRecord record = SlotsGet(__instance);
            if (record == null || record.Depth != 0 || record.Initializing) return;
            SlotsReconcile(record, SlotsRead(__instance), "Update", "Unknown");
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(SnapZone), "OnDisable")]
    private static void Slots_OnDisable_Prefix(SnapZone __instance)
    {
        Safe("Slots.OnDisable", () =>
        {
            SlotsCheckScene();
            if (SlotsRecords.TryGetValue((SlotsScene, __instance.GetInstanceID()), out var record)) SlotsForget(record);
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "Update")]
    private static void Slots_PlayerUpdate_Postfix()
    {
        Safe("Slots.FlushAfterPlayerUpdate", () =>
        {
            if (inventoryEvents.Value && SlotsPendingTakes.Count > 0) SlotsFlushPending();
        });
    }

    #endregion

    #region Item interactions

    private sealed class ItemsSnapshot
    {
        internal string Value;
        internal string Hand;
        internal bool? Boolean;
    }

    private sealed class ItemsObservedState
    {
        internal string Value;
        internal bool Enabled;
        internal bool InMouth;
        internal bool InBarrel;
        internal bool Pouring;
        internal int Count;
        internal string Kind;
    }

    private static readonly Dictionary<(int, string), ItemsObservedState> itemsObserved = new();
    private static int itemsScene = int.MinValue;

    private static bool ItemsActive(GameObject value) => value != null && value.activeInHierarchy;

    private static ItemsSnapshot ItemsCapture(Component source, string hook, Func<string> read, bool? boolean = null)
    {
        ItemsSnapshot result = null;
        Safe(hook, () => result = new ItemsSnapshot { Value = read(), Hand = ItemHand(source), Boolean = boolean });
        return result;
    }

    private static void ItemsChange(Component source, string eventName, ItemsSnapshot before, string after,
        string details = "", bool includeUnchangedCall = false, bool? afterBoolean = null)
    {
        if (before == null) return;
        bool changed = before.Value != after;
        if (!changed && !includeUnchangedCall) return;
        if (Emit("Items." + eventName + (changed ? ".StateChanged" : ".Called"), source,
            $"hand={before.Hand}; before={before.Value}; after={after}; {details}", .03f))
        {
            foreach (string hand in EventHands(before.Hand))
            {
                if (eventName is "FoodNew.Open" or "CannedFood.Open")
                {
                    if (changed && before.Boolean == false && afterBoolean == true)
                        if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
                }
                // Dynamo button callbacks only request UVflash; its successful
                // callback below owns the named effect.
            }
        }
    }

    // The first sample is explicitly a baseline. These observations do not infer
    // success from OnTriggerStay or treat OnEnable as equipment installation.
    private static void ItemsTrack(Component source, string channel, ItemsObservedState state, string details = "")
    {
        int scene = SceneManager.GetActiveScene().handle;
        if (scene != itemsScene || itemsObserved.Count > 4096)
        {
            itemsScene = scene;
            itemsObserved.Clear();
        }
        var key = (source.GetInstanceID(), channel);
        bool known = itemsObserved.TryGetValue(key, out var previous);
        if (known && previous.Value == state.Value) return;
        itemsObserved[key] = state;
        if (Emit("Items." + (known ? "StateChanged." : "StateBaseline.") + channel, source,
            $"hand={ItemHand(source)}; before={(known ? previous.Value : "unobserved")}; after={state.Value}; {details}"))
        {
            if (!known)
            {
                return;
            }
            if (channel == "Filter.Equipped")
            {
                foreach (string hand in EventHands(source))
                    if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
                return;
            }
            foreach (string hand in EventHands(source))
            {
                switch (channel)
                {
                    case "Flashlight.LightEnabled":
                        if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
                        break;
                    case "Match.Lit":
                        _TrueGear.Play(hand + (state.Enabled ? "MatchLight" : "MatchExtinguish"));
                        break;
                    case "Cigarette.Ignited":
                        if (state.Enabled && InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
                        break;
                    case "MedKit.Open":
                        if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
                        break;
                    case "CigarettesPack.Contents":
                        if (previous.Enabled != state.Enabled || previous.Count != state.Count)
                            if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
                        break;
                    case "WaterFlask.State":
                        if (previous.Enabled != state.Enabled)
                            if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
                        break;
                }
            }
        }
    }

    private static void ItemsFlashlightState(Flashlight light)
    {
        if (light.SpotLight == null) return;
        ItemsTrack(light, "Flashlight.LightEnabled", new ItemsObservedState
        {
            Value = light.SpotLight.enabled.ToString(), Enabled = light.SpotLight.enabled
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Flashlight), "OnTrigger")]
    private static void Items_Flashlight_Trigger_Postfix(Flashlight __instance, float triggerValue)
    {
        Safe("Items.Flashlight.OnTrigger", () => ItemsFlashlightState(__instance));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Flashlight), "OnTriggerUp")]
    private static void Items_Flashlight_TriggerUp_Postfix(Flashlight __instance)
    {
        Safe("Items.Flashlight.OnTriggerUp", () => ItemsFlashlightState(__instance));
    }

    private static string ItemsDynamoState(DynamoFlashlight item) =>
        $"intensity={Float(item.currentIntensity)}, uvReady={item.UVflashIsReady}, inverted={item.SwapedUpsideDown}";

    [HarmonyPrefix, HarmonyPatch(typeof(DynamoFlashlight), "OnButton1Down")]
    private static void Items_Dynamo_Button1_Prefix(DynamoFlashlight __instance, out ItemsSnapshot __state) =>
        __state = ItemsCapture(__instance, "Items.Dynamo.Button1.Before", () => ItemsDynamoState(__instance));

    [HarmonyPostfix, HarmonyPatch(typeof(DynamoFlashlight), "OnButton1Down")]
    private static void Items_Dynamo_Button1_Postfix(DynamoFlashlight __instance, ItemsSnapshot __state)
    {
        Safe("Items.Dynamo.Button1", () => ItemsChange(__instance, "DynamoFlashlight.Button1", __state,
            ItemsDynamoState(__instance), "uvRequestOnly=true", true));
    }

    [HarmonyPrefix, HarmonyPatch(typeof(DynamoFlashlight), "OnButton2Down")]
    private static void Items_Dynamo_Button2_Prefix(DynamoFlashlight __instance, out ItemsSnapshot __state) =>
        __state = ItemsCapture(__instance, "Items.Dynamo.Button2.Before", () => ItemsDynamoState(__instance));

    [HarmonyPostfix, HarmonyPatch(typeof(DynamoFlashlight), "OnButton2Down")]
    private static void Items_Dynamo_Button2_Postfix(DynamoFlashlight __instance, ItemsSnapshot __state)
    {
        Safe("Items.Dynamo.Button2", () => ItemsChange(__instance, "DynamoFlashlight.Button2", __state,
            ItemsDynamoState(__instance), "uvRequestOnly=true", true));
    }

    [HarmonyPrefix, HarmonyPatch(typeof(DynamoFlashlight), "UVflash")]
    private static void Items_Dynamo_UV_Prefix(DynamoFlashlight __instance, out ItemsSnapshot __state) =>
        __state = ItemsCapture(__instance, "Items.Dynamo.UVflash.Before", () => ItemsDynamoState(__instance), __instance.UVflashIsReady);

    [HarmonyPostfix, HarmonyPatch(typeof(DynamoFlashlight), "UVflash")]
    private static void Items_Dynamo_UV_Postfix(DynamoFlashlight __instance, ItemsSnapshot __state)
    {
        Safe("Items.Dynamo.UVflash", () =>
        {
            if (Emit("Items.DynamoFlashlight.UVflash.Called", __instance,
                $"hand={__state?.Hand ?? ItemHand(__instance)}; {ItemsDynamoState(__instance)}; uvObjectActive={ItemsActive(__instance.UVLight)}; wasReady={__state?.Boolean}", 0f))
            {
                if (__state?.Boolean == true && !__instance.UVflashIsReady)
                    foreach (string hand in EventHands(__state.Hand))
                        if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
            }
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(DynamoFlashlight), "Swap")]
    private static void Items_Dynamo_Swap_Prefix(DynamoFlashlight __instance, out ItemsSnapshot __state) =>
        __state = ItemsCapture(__instance, "Items.Dynamo.Swap.Before", () => ItemsDynamoState(__instance), __instance.SwapedUpsideDown);

    [HarmonyPostfix, HarmonyPatch(typeof(DynamoFlashlight), "Swap")]
    private static void Items_Dynamo_Swap_Postfix(DynamoFlashlight __instance, ItemsSnapshot __state)
    {
        Safe("Items.Dynamo.Swap", () =>
        {
            if (Emit("Items.DynamoFlashlight.Swap.Called", __instance,
                $"hand={ItemHand(__instance)}; inverted={__instance.SwapedUpsideDown}", 0f))
            {
                if (__state?.Boolean != null && __state.Boolean.Value != __instance.SwapedUpsideDown)
                    foreach (string hand in EventHands(__state.Hand))
                        if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
            }
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(HeadLight), "SwitchLight")]
    private static void Items_HeadLight_Switch_Postfix(HeadLight __instance)
    {
        Safe("Items.HeadLight.SwitchLight", () =>
        {
            if (Emit("Items.HeadLight.SwitchLight.Called", __instance,
                $"hand={ItemHand(__instance)}; switch={__instance.Switch}; device={__instance.CurrentDevice}; headlampActive={ItemsActive(__instance.SimpleHeadLight)}; nightVisionActive={ItemsActive(__instance.NightVisionLight)}", .1f))
            {
                var hands = EventHands(__instance).ToArray();
                if (hands.Length > 0)
                {
                    foreach (string hand in hands)
                        if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
                }
            }
        });
    }

    private static void ItemsFilterState(Filter item)
    {
        ItemsTrack(item, "Filter.Equipped", new ItemsObservedState
        {
            Value = item.Equiped.ToString(), Enabled = item.Equiped
        },
            $"remainingMinutes={item.minutesLeft}; remainingSeconds={item.secondsLeft}; lifecycleIsNotUserAction=true");
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Filter), "Update")]
    private static void Items_Filter_Update_Postfix(Filter __instance)
    {
        Safe("Items.Filter.Update", () =>
        {
            if (Sample(__instance, "Items.Filter", .2f)) ItemsFilterState(__instance);
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Filter), "OnEnable")]
    private static void Items_Filter_Enable_Postfix(Filter __instance)
    {
        Safe("Items.Filter.OnEnable", () => ItemsFilterState(__instance));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Filter), "OnDisable")]
    private static void Items_Filter_Disable_Postfix(Filter __instance)
    {
        Safe("Items.Filter.OnDisable", () => ItemsFilterState(__instance));
    }

    private static void ItemsLighterCall(Lighter item, string callback, ItemsSnapshot before = null)
    {
        if (Emit("Items.Lighter." + callback + ".Called", item,
            $"hand={ItemHand(item)}; open={item.openbool}; flippoOpen={item.flippoOpen}; flameActive={ItemsActive(item.Flame)}; flameFxActive={ItemsActive(item.FlameFX)}; delayedEffectUnconfirmed=true", callback == "CloseLigghter" ? 0f : .1f))
        {
            foreach (string hand in EventHands(before?.Hand ?? ItemHand(item)))
            {
                if (callback == "Flick" || callback == "CloseLigghter" && before?.Boolean == true && !item.openbool)
                    if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
            }
        }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Lighter), "Flick")]
    private static void Items_Lighter_Flick_Postfix(Lighter __instance)
    {
        Safe("Items.Lighter.Flick", () => ItemsLighterCall(__instance, "Flick"));
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Lighter), "CloseLigghter")]
    private static void Items_Lighter_Close_Prefix(Lighter __instance, out ItemsSnapshot __state) =>
        __state = ItemsCapture(__instance, "Items.Lighter.CloseLigghter.Before", () => __instance.openbool.ToString(), __instance.openbool);

    [HarmonyPostfix, HarmonyPatch(typeof(Lighter), "CloseLigghter")]
    private static void Items_Lighter_Close_Postfix(Lighter __instance, ItemsSnapshot __state)
    {
        Safe("Items.Lighter.CloseLigghter", () => ItemsLighterCall(__instance, "CloseLigghter", __state));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Lighter), "OnTriggerUp")]
    private static void Items_Lighter_TriggerUp_Postfix(Lighter __instance)
    {
        Safe("Items.Lighter.OnTriggerUp", () => ItemsLighterCall(__instance, "OnTriggerUp"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(BurningMatch), "Update")]
    private static void Items_Match_Update_Postfix(BurningMatch __instance)
    {
        Safe("Items.BurningMatch.Update", () =>
        {
            if (!Sample(__instance, "Items.Match", .15f)) return;
            ItemsTrack(__instance, "Match.Lit", new ItemsObservedState
            {
                Value = __instance.MatchLit.ToString(), Enabled = __instance.MatchLit
            });
        });
    }

    private static void ItemsCigaretteState(Cigarette item)
    {
        ItemsTrack(item, "Cigarette.Ignited", new ItemsObservedState
        {
            Value = item.Ignited.ToString(), Enabled = item.Ignited,
            Kind = item.isCigar ? "Cigar" : "Cigarette"
        }, $"cigar={item.isCigar}");
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Cigarette), "Ignite")]
    private static void Items_Cigarette_Ignite_Prefix(Cigarette __instance)
        => Safe("Items.Cigarette.Ignite.Before", () => ItemsCigaretteState(__instance));

    [HarmonyPostfix, HarmonyPatch(typeof(Cigarette), "Ignite")]
    private static void Items_Cigarette_Ignite_Postfix(Cigarette __instance)
    {
        Safe("Items.Cigarette.Ignite", () =>
        {
            Emit("Items.Cigarette.Ignite.Called", __instance,
                $"hand={ItemHand(__instance)}; ignited={__instance.Ignited}; cigar={__instance.isCigar}; delayedEffectUnconfirmed=true", .15f);
            ItemsCigaretteState(__instance);
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Cigarette), "FixedUpdate")]
    private static void Items_Cigarette_State_Postfix(Cigarette __instance)
    {
        Safe("Items.Cigarette.FixedUpdate", () =>
        {
            if (!Sample(__instance, "Items.Cigarette", .2f)) return;
            ItemsCigaretteState(__instance);
        });
    }

    private static void ItemsPackState(CigarettesPack item, string callback)
    {
        ItemsTrack(item, "CigarettesPack.Contents", new ItemsObservedState
        {
            Value = $"open={item.openbool}, count={item.CigsNumber}", Enabled = item.openbool,
            Count = item.CigsNumber, Kind = item.ArrowsPack ? "ArrowPack" : "CigarettePack"
        },
            $"callback={callback}; arrowsPack={item.ArrowsPack}; countChangeIsNotConsumption=true");
    }

    [HarmonyPostfix, HarmonyPatch(typeof(CigarettesPack), "OpenPack")]
    private static void Items_Pack_Open_Postfix(CigarettesPack __instance)
    {
        Safe("Items.CigarettesPack.OpenPack", () => ItemsPackState(__instance, "OpenPack"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(CigarettesPack), "ClosePack")]
    private static void Items_Pack_Close_Postfix(CigarettesPack __instance)
    {
        Safe("Items.CigarettesPack.ClosePack", () => ItemsPackState(__instance, "ClosePack"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(CigarettesPack), "TakeCig")]
    private static void Items_Pack_Take_Postfix(CigarettesPack __instance)
    {
        Safe("Items.CigarettesPack.TakeCig", () => ItemsPackState(__instance, "TakeCig"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(CigarettesPack), "TakeCigByHand")]
    private static void Items_Pack_TakeHand_Postfix(CigarettesPack __instance)
    {
        Safe("Items.CigarettesPack.TakeCigByHand", () => ItemsPackState(__instance, "TakeCigByHand"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(CigarettesPack), "AddBack")]
    private static void Items_Pack_AddBack_Postfix(CigarettesPack __instance)
    {
        Safe("Items.CigarettesPack.AddBack", () => ItemsPackState(__instance, "AddBack"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(CigarettesPack), "RemoveCig")]
    private static void Items_Pack_Remove_Postfix(CigarettesPack __instance)
    {
        Safe("Items.CigarettesPack.RemoveCig", () => ItemsPackState(__instance, "RemoveCig"));
    }

    [HarmonyPrefix, HarmonyPatch(typeof(FoodNew), "Open")]
    private static void Items_Food_Open_Prefix(FoodNew __instance, out ItemsSnapshot __state) =>
        __state = ItemsCapture(__instance, "Items.FoodNew.Open.Before", () => __instance.isOpen.ToString(), __instance.isOpen);

    [HarmonyPostfix, HarmonyPatch(typeof(FoodNew), "Open")]
    private static void Items_Food_Open_Postfix(FoodNew __instance, ItemsSnapshot __state)
    {
        Safe("Items.FoodNew.Open", () => ItemsChange(__instance, "FoodNew.Open", __state,
            __instance.isOpen.ToString(), "openFlagObserved=true", true, __instance.isOpen));
    }

    [HarmonyPrefix, HarmonyPatch(typeof(CannedFood), "Open")]
    private static void Items_Can_Open_Prefix(CannedFood __instance, out ItemsSnapshot __state) =>
        __state = ItemsCapture(__instance, "Items.CannedFood.Open.Before", () => __instance.isOpen.ToString(), __instance.isOpen);

    [HarmonyPostfix, HarmonyPatch(typeof(CannedFood), "Open")]
    private static void Items_Can_Open_Postfix(CannedFood __instance, ItemsSnapshot __state)
    {
        Safe("Items.CannedFood.Open", () => ItemsChange(__instance, "CannedFood.Open", __state,
            __instance.isOpen.ToString(), "openFlagObserved=true", true, __instance.isOpen));
    }

    private static void ItemsBottleState(WaterFlask item, string callback)
    {
        ItemsTrack(item, "WaterFlask.State", new ItemsObservedState
        {
            Value = $"open={item.isBottleOpen}, inMouth={item.InMouth}, inBarrel={item.InBarrel}, drinkingOrFilling={item.DrinkingFiilinInProccess}, pouring={(item.RunningWater != null && item.RunningWater.isPlaying)}",
            Enabled = item.isBottleOpen, InMouth = item.InMouth, InBarrel = item.InBarrel,
            Pouring = item.RunningWater != null && item.RunningWater.isPlaying
        },
            $"callback={callback}; waterLevel={Float(item.currentWaterLevel)}; healthOrHydrationEffectUnconfirmed=true");
    }

    [HarmonyPostfix, HarmonyPatch(typeof(WaterFlask), "OpenBottle")]
    private static void Items_Bottle_Open_Postfix(WaterFlask __instance)
    {
        Safe("Items.WaterFlask.OpenBottle", () => ItemsBottleState(__instance, "OpenBottle"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(WaterFlask), "CloseBottle")]
    private static void Items_Bottle_Close_Postfix(WaterFlask __instance)
    {
        Safe("Items.WaterFlask.CloseBottle", () => ItemsBottleState(__instance, "CloseBottle"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(WaterFlask), "OpenBottleByTrigger")]
    private static void Items_Bottle_OpenTrigger_Postfix(WaterFlask __instance)
    {
        Safe("Items.WaterFlask.OpenBottleByTrigger", () => ItemsBottleState(__instance, "OpenBottleByTrigger"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(WaterFlask), "CloseBottleByTrigger")]
    private static void Items_Bottle_CloseTrigger_Postfix(WaterFlask __instance)
    {
        Safe("Items.WaterFlask.CloseBottleByTrigger", () => ItemsBottleState(__instance, "CloseBottleByTrigger"));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(WaterFlask), "Update")]
    private static void Items_Bottle_Update_Postfix(WaterFlask __instance)
    {
        Safe("Items.WaterFlask.Update", () =>
        {
            if (Sample(__instance, "Items.WaterFlask", .2f)) ItemsBottleState(__instance, "Update");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(MedKit), "Update")]
    private static void Items_MedKit_Update_Postfix(MedKit __instance)
    {
        Safe("Items.MedKit.Update", () =>
        {
            if (!Sample(__instance, "Items.MedKit", .2f)) return;
            ItemsTrack(__instance, "MedKit.Open", new ItemsObservedState
            {
                Value = __instance.openbool.ToString(), Enabled = __instance.openbool,
                Kind = __instance.CigarsBox ? "CigarBox" : "MedKit"
            }, $"cigarsBox={__instance.CigarsBox}");
        });
    }

    private sealed class ArmPouchContactScope
    {
        public ArmPouch Source;
        public string Hand;
    }

    [ThreadStatic] private static ArmPouchContactScope armPouchContact;

    // The pouch is worn on an arm, so its own position does not identify the
    // interacting hand. Keep the actual collider only for this trigger call.
    private static void ArmPouchCaptureContact(ArmPouch source, Collider contact, out ArmPouchContactScope previous)
    {
        previous = armPouchContact;
        var scope = new ArmPouchContactScope { Source = source, Hand = "Unknown" };
        armPouchContact = scope;
        Safe("Items.ArmPouch.Contact", () =>
        {
            var grabber = contact == null ? null : contact.GetComponentInParent<Grabber>();
            scope.Hand = grabber != null ? grabber.HandSide.ToString() : ItemHand(contact);
        });
    }

    private static string ArmPouchInteractionHand(ArmPouch source) =>
        armPouchContact != null && armPouchContact.Source == source ? armPouchContact.Hand : ItemHand(source);

    private static ItemsSnapshot ItemsArmPouchCapture(ArmPouch source)
    {
        ItemsSnapshot result = null;
        Safe("Items.ArmPouch.Before", () => result = new ItemsSnapshot
        {
            Value = source.readytoclose.ToString(), Boolean = source.readytoclose,
            Hand = ArmPouchInteractionHand(source)
        });
        return result;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(ArmPouch), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void Items_ArmPouch_Enter_Prefix(ArmPouch __instance, Collider __0, out ArmPouchContactScope __state)
        => ArmPouchCaptureContact(__instance, __0, out __state);

    [HarmonyPostfix, HarmonyPatch(typeof(ArmPouch), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void Items_ArmPouch_Enter_Postfix(ArmPouchContactScope __state)
        => armPouchContact = __state;

    [HarmonyFinalizer, HarmonyPatch(typeof(ArmPouch), "OnTriggerEnter", new Type[] { typeof(Collider) })]
    private static void Items_ArmPouch_Enter_Finalizer(ArmPouchContactScope __state)
        => armPouchContact = __state;

    [HarmonyPrefix, HarmonyPatch(typeof(ArmPouch), "OnTriggerExit", new Type[] { typeof(Collider) })]
    private static void Items_ArmPouch_Exit_Prefix(ArmPouch __instance, Collider __0, out ArmPouchContactScope __state)
        => ArmPouchCaptureContact(__instance, __0, out __state);

    [HarmonyPostfix, HarmonyPatch(typeof(ArmPouch), "OnTriggerExit", new Type[] { typeof(Collider) })]
    private static void Items_ArmPouch_Exit_Postfix(ArmPouchContactScope __state)
        => armPouchContact = __state;

    [HarmonyFinalizer, HarmonyPatch(typeof(ArmPouch), "OnTriggerExit", new Type[] { typeof(Collider) })]
    private static void Items_ArmPouch_Exit_Finalizer(ArmPouchContactScope __state)
        => armPouchContact = __state;

    [HarmonyPrefix, HarmonyPatch(typeof(ArmPouch), "Open")]
    private static void Items_ArmPouch_Open_Prefix(ArmPouch __instance, out ItemsSnapshot __state) =>
        __state = ItemsArmPouchCapture(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(ArmPouch), "Open")]
    private static void Items_ArmPouch_Open_Postfix(ArmPouch __instance, ItemsSnapshot __state)
    {
        Safe("Items.ArmPouch.Open", () =>
        {
            string interactionHand = __state?.Hand ?? ArmPouchInteractionHand(__instance);
            if (Emit("Items.ArmPouch.Open.Called", __instance,
                $"hand={interactionHand}; slotActive={ItemsActive(__instance.Slot)}; readyToClose={__instance.readytoclose}; animationCompletionUnconfirmed=true", 0f))
            {
                // Slot activation is delayed; readytoclose changes when the
                // native opening action starts, before animation completion.
                if (__state?.Boolean == false && __instance.readytoclose)
                    foreach (string hand in EventHands(interactionHand))
                        if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
            }
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(ArmPouch), "Close")]
    private static void Items_ArmPouch_Close_Prefix(ArmPouch __instance, out ItemsSnapshot __state) =>
        __state = ItemsArmPouchCapture(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(ArmPouch), "Close")]
    private static void Items_ArmPouch_Close_Postfix(ArmPouch __instance, ItemsSnapshot __state)
    {
        Safe("Items.ArmPouch.Close", () =>
        {
            string interactionHand = __state?.Hand ?? ArmPouchInteractionHand(__instance);
            if (Emit("Items.ArmPouch.Close.Called", __instance,
                $"hand={interactionHand}; slotActive={ItemsActive(__instance.Slot)}; readyToClose={__instance.readytoclose}; animationCompletionUnconfirmed=true", 0f))
            {
                if (__state?.Boolean == true && !__instance.readytoclose)
                    foreach (string hand in EventHands(interactionHand))
                        if (InteractionFirst(hand)) _TrueGear.Play(hand + "Interact");
            }
        });
    }

    private sealed class ItemsGrenadeSnapshot
    {
        internal bool Ready;
        internal bool Thrown;
        internal string Hand;
    }

    private static readonly HashSet<int> GrenadeFuseStarted = new();

    private static string ItemsGrenadeHand(TNT item, string callback)
    {
        string actionHand = ItemHand(item.grabbable != null ? item.grabbable : item);
        if (callback is "RingDetached" or "RingAttached")
        {
            Grabbable pinItem = item.PinSlot != null ? item.PinSlot.HeldItem : null;
            if (pinItem == null && item.Ring != null) pinItem = item.Ring.GetComponent<Grabbable>();
            string pinHand = ItemHand(pinItem);
            // Prefer the pin's real holder; otherwise report the known grenade holder.
            if (EventHands(pinHand).Any()) actionHand = pinHand;
        }
        return actionHand;
    }

    private static ItemsGrenadeSnapshot ItemsGrenadeCapture(TNT item, string callback)
    {
        ItemsGrenadeSnapshot result = null;
        Safe("Items.Grenade." + callback + ".Before", () => result = new ItemsGrenadeSnapshot
        {
            Ready = item.readytoexplode, Thrown = item.alreadthrowed,
            Hand = ItemsGrenadeHand(item, callback)
        });
        return result;
    }

    private static void ItemsGrenadeCall(TNT item, string callback, ItemsGrenadeSnapshot before)
    {
        string pin = item.PinSlot == null ? "unknown" : (item.PinSlot.HeldItem != null).ToString();
        string actionHand = before?.Hand;
        if (!EventHands(actionHand).Any()) actionHand = ItemsGrenadeHand(item, callback);
        bool emitted = Emit("Items.Grenade." + callback + ".Called", item,
            $"hand={actionHand}; heldHands={ItemHand(item)}; pinSlotOccupied={pin}; readyToExplode={item.readytoexplode}; alreadyThrown={item.alreadthrowed}; readyForImpact={item.readyForImpact}; wasReady={before?.Ready}; wasThrown={before?.Thrown}", 0f);
        int id = item.GetInstanceID();
        if (!item.readytoexplode) GrenadeFuseStarted.Remove(id);
        if (emitted && before != null)
        {
            string[] hands = EventHands(actionHand).ToArray();
            if (hands.Length == 0) return;
            string operation = null;
            if (callback == "RingDetached" && !before.Ready && item.readytoexplode) operation = "PullGrenadePin";
            else if (callback == "RingAttached" && before.Ready && !item.readytoexplode) operation = "InsertGrenadePin";
            else if (callback == "Throw" && !before.Thrown && item.alreadthrowed) operation = "ThrowGrenade";
            // The pin may already have armed the grenade before its timer is
            // started. Mark the timer separately, once per armed phase, after
            // confirming a hand so a later known-hand callback can still play.
            else if (callback == "StartExolisionTimer" && item.readytoexplode && GrenadeFuseStarted.Add(id)) operation = "GrenadeFuseStart";
            foreach (string hand in hands)
            {
                if (operation != null) _TrueGear.Play(hand + operation);
            }
        }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(TNT), "RingDetached")]
    private static void Items_Grenade_RingDetached_Prefix(TNT __instance, out ItemsGrenadeSnapshot __state) =>
        __state = ItemsGrenadeCapture(__instance, "RingDetached");

    [HarmonyPostfix, HarmonyPatch(typeof(TNT), "RingDetached")]
    private static void Items_Grenade_RingDetached_Postfix(TNT __instance, ItemsGrenadeSnapshot __state)
    {
        Safe("Items.TNT.RingDetached", () => ItemsGrenadeCall(__instance, "RingDetached", __state));
    }

    [HarmonyPrefix, HarmonyPatch(typeof(TNT), "RingAttached")]
    private static void Items_Grenade_RingAttached_Prefix(TNT __instance, out ItemsGrenadeSnapshot __state) =>
        __state = ItemsGrenadeCapture(__instance, "RingAttached");

    [HarmonyPostfix, HarmonyPatch(typeof(TNT), "RingAttached")]
    private static void Items_Grenade_RingAttached_Postfix(TNT __instance, ItemsGrenadeSnapshot __state)
    {
        Safe("Items.TNT.RingAttached", () => ItemsGrenadeCall(__instance, "RingAttached", __state));
    }

    [HarmonyPrefix, HarmonyPatch(typeof(TNT), "StartExolisionTimer")]
    private static void Items_Grenade_Timer_Prefix(TNT __instance, out ItemsGrenadeSnapshot __state) =>
        __state = ItemsGrenadeCapture(__instance, "StartExolisionTimer");

    [HarmonyPostfix, HarmonyPatch(typeof(TNT), "StartExolisionTimer")]
    private static void Items_Grenade_Timer_Postfix(TNT __instance, ItemsGrenadeSnapshot __state)
    {
        Safe("Items.TNT.StartExolisionTimer", () => ItemsGrenadeCall(__instance, "StartExolisionTimer", __state));
    }

    [HarmonyPrefix, HarmonyPatch(typeof(TNT), "Throw")]
    private static void Items_Grenade_Throw_Prefix(TNT __instance, out ItemsGrenadeSnapshot __state) =>
        __state = ItemsGrenadeCapture(__instance, "Throw");

    [HarmonyPostfix, HarmonyPatch(typeof(TNT), "Throw")]
    private static void Items_Grenade_Throw_Postfix(TNT __instance, ItemsGrenadeSnapshot __state)
    {
        Safe("Items.TNT.Throw", () => ItemsGrenadeCall(__instance, "Throw", __state));
    }

    #endregion

    #region Backpack and other interactions

    private static string SlotItem(SnapZone slot) => slot.HeldItem == null
        ? "empty" : $"{ObjectName(slot.HeldItem)}#{slot.HeldItem.GetInstanceID()}";

    private static string SlotPath(Component source)
    {
        var current = source.transform;
        string path = current.name;
        for (int i = 0; i < 5 && current.parent != null; i++)
        {
            current = current.parent;
            path = current.name + "/" + path;
        }
        return path;
    }

    private static string BackpackCaptureHand(BackpackFloating source)
    {
        string hand = "Unknown";
        Safe("Backpack.CaptureHand", () => hand = ItemHand(source));
        return hand;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(BackpackFloating), "EnableFloating")]
    private static void Backpack_EnableFloating_Prefix(BackpackFloating __instance, out string __state)
        => __state = BackpackCaptureHand(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(BackpackFloating), "EnableFloating")]
    private static void Backpack_EnableFloating_Postfix(BackpackFloating __instance, string __state)
    {
        Safe("Backpack.EnableFloating", () =>
        {
            if (inventoryEvents.Value && Emit("Backpack.EnableFloating.Called", __instance, "", .1f))
            {
                foreach (string hand in EventHands(__state)) _TrueGear.Play(hand + "BackpackFloatingStart");
            }
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(BackpackFloating), "DisableFloating")]
    private static void Backpack_DisableFloating_Prefix(BackpackFloating __instance, out string __state)
        => __state = BackpackCaptureHand(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(BackpackFloating), "DisableFloating")]
    private static void Backpack_DisableFloating_Postfix(BackpackFloating __instance, string __state)
    {
        Safe("Backpack.DisableFloating", () =>
        {
            if (inventoryEvents.Value) Emit("Backpack.DisableFloating.Called", __instance, "", .1f);
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(BackpackFloating), "PlayOpenSound")]
    private static void Backpack_PlayOpenSound_Prefix(BackpackFloating __instance, out string __state)
        => __state = BackpackCaptureHand(__instance);

    [HarmonyPostfix, HarmonyPatch(typeof(BackpackFloating), "PlayOpenSound")]
    private static void Backpack_PlayOpenSound_Postfix(BackpackFloating __instance, string __state)
    {
        Safe("Backpack.PlayOpenSound", () =>
        {
            if (inventoryEvents.Value) Emit("Backpack.OpenSound.Called", __instance, "", .1f);
        });
    }

    #endregion

    #region Confirmed bandaging

    private sealed class BandageSession
    {
        internal Bandage Source;
        internal int LastStep;
        internal int FullWraps;
    }

    private sealed class BandageEndScope
    {
        internal BandageEndScope Parent;
        internal BandageSession Session;
        internal int SourceId;
        internal PlayerBase Player;
        internal bool Eligible;
        internal bool Healed;
        internal bool Reset;
        internal bool Completed;
    }

    private static readonly Dictionary<(int Scene, int Id), BandageSession> BandageSessions = new();
    [ThreadStatic] private static BandageEndScope currentBandageEndScope;

    // Wraps is a quarter-zone sequence, not a count of complete revolutions.
    // The first zone is step 1; returning to it at 5, 9 and 13 completes a circle.
    private static int BandageFullWraps(int step) => Math.Clamp((step - 1) / 4, 0, 3);

    private static string BandageDetails(BandageSession session) =>
        $"wraps={session.FullWraps}; totalWraps=3; quarterStep={session.LastStep}";

    private static BandageSession BandageGetSession(Bandage source, bool allowStart)
    {
        if (source == null) return null;
        CheckScene();
        var key = (source.gameObject.scene.handle, source.GetInstanceID());
        if (BandageSessions.TryGetValue(key, out var session)) return session;
        if (!allowStart || !source.isHeld || !source.isWrapping || source.currentHand == null) return null;
        session = new BandageSession
        {
            Source = source,
            LastStep = 0, FullWraps = 0
        };
        if (BandageSessions.Count >= 256) BandageSessions.Clear();
        BandageSessions[key] = session;
        if (Emit("Bandage.Started", source, BandageDetails(session)))
        {
            _TrueGear.Play("BandageStart");
        }
        return session;
    }

    private static void BandageObserveWraps(Bandage source)
    {
        if (source == null || !source.isHeld || !source.isWrapping) return;
        var session = BandageGetSession(source, true);
        if (session == null) return;
        int step = source.Wraps;
        if (step <= session.LastStep || step < 1 || step > 13) return;
        session.LastStep = step;
        int complete = BandageFullWraps(step);
        // A callback can be observed after more than one quarter has advanced.
        // Report only the new full circles, never one event per Update or contact.
        while (session.FullWraps < complete)
        {
            session.FullWraps++;
            if (Emit("Bandage.Wrap", source, BandageDetails(session)))
            {
                _TrueGear.Play("BandageWrap");
            }
        }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Bandage), "StartBandageProcess")]
    private static void Bandage_Start_Postfix(Bandage __instance)
    {
        Safe("Bandage.StartBandageProcess", () => BandageGetSession(__instance, true));
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Bandage), "Wrap")]
    private static void Bandage_Wrap_Postfix(Bandage __instance)
    {
        Safe("Bandage.Wrap", () => BandageObserveWraps(__instance));
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Bandage), "ResetBandageProcess")]
    private static void Bandage_Reset_Prefix(Bandage __instance, out BandageSession __state)
    {
        BandageSession state = null;
        Safe("Bandage.ResetBandageProcess.Before", () => state = BandageGetSession(__instance, false));
        __state = state;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Bandage), "ResetBandageProcess")]
    private static void Bandage_Reset_Postfix(Bandage __instance, BandageSession __state)
    {
        Safe("Bandage.ResetBandageProcess.After", () =>
        {
            if (__state == null || __instance.isWrapping || __instance.Wraps != 0) return;
            for (var scope = currentBandageEndScope; scope != null; scope = scope.Parent)
            {
                if (scope.SourceId != __instance.GetInstanceID()) continue;
                // EndBandaging drops the roll and resets it before HealBleeding.
                scope.Reset = true;
                return;
            }
            BandageSessions.Remove((__instance.gameObject.scene.handle, __instance.GetInstanceID()));
            if (Emit("Bandage.Cancelled", __instance, BandageDetails(__state) + "; reason=ResetBandageProcess"))
            {
                _TrueGear.Play("BandageCancel");
            }
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Bandage), "EndBandaging")]
    private static void Bandage_End_Prefix(Bandage __instance, out BandageEndScope __state)
    {
        BandageEndScope state = null;
        Safe("Bandage.EndBandaging.Before", () =>
        {
            if (__instance == null) return;
            CheckScene();
            // Capture before native DropHoldingItem -> OnRelease -> Reset clears
            // isWrapping and Wraps. This also preserves the final third circle.
            BandageObserveWraps(__instance);
            state = new BandageEndScope
            {
                Parent = currentBandageEndScope, SourceId = __instance.GetInstanceID(),
                Session = BandageGetSession(__instance, false), Player = __instance.PlayerBase,
                Eligible = __instance.isHeld && __instance.isWrapping && __instance.Wraps >= 13
            };
            currentBandageEndScope = state;
        });
        __state = state;
    }

    private static void BandageHealingConfirmed(PlayerBase player)
    {
        if (player == null) return;
        for (var scope = currentBandageEndScope; scope != null; scope = scope.Parent)
        {
            if (!scope.Eligible || scope.Player == null || scope.Player.GetInstanceID() != player.GetInstanceID()) continue;
            scope.Healed = true;
            break;
        }
    }

    private static void BandageLeaveEnd(BandageEndScope scope)
    {
        if (scope != null && ReferenceEquals(currentBandageEndScope, scope)) currentBandageEndScope = scope.Parent;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Bandage), "EndBandaging")]
    private static void Bandage_End_Postfix(Bandage __instance, BandageEndScope __state)
    {
        Safe("Bandage.EndBandaging.After", () =>
        {
            if (__state?.Session == null || __state.Completed) return;
            if (__state.Eligible && __state.Healed)
            {
                __state.Completed = true;
                BandageSessions.Remove((__instance.gameObject.scene.handle, __state.SourceId));
                if (Emit("Bandage.Completed", __instance, BandageDetails(__state.Session) +
                    "; confirmedBy=PlayerBase.HealBleeding; bleedingAfter=" + __state.Player.isBleeding))
                {
                    _TrueGear.Play("BandageComplete");
                }
            }
            else if (__state.Reset)
            {
                BandageSessions.Remove((__instance.gameObject.scene.handle, __state.SourceId));
                if (Emit("Bandage.Cancelled", __instance, BandageDetails(__state.Session) + "; reason=EndWithoutConfirmedHealing"))
                {
                    _TrueGear.Play("BandageCancel");
                }
            }
        });
        BandageLeaveEnd(__state);
    }

    [HarmonyFinalizer, HarmonyPatch(typeof(Bandage), "EndBandaging")]
    private static Exception Bandage_End_Finalizer(Exception __exception, BandageEndScope __state)
    {
        if (__exception != null && __state?.Session != null && __state.Reset && !__state.Completed)
        {
            Safe("Bandage.EndBandaging.Failed", () =>
            {
                var source = __state.Session.Source;
                if (source == null) return;
                BandageSessions.Remove((source.gameObject.scene.handle, __state.SourceId));
                if (Emit("Bandage.Cancelled", source, BandageDetails(__state.Session) + "; reason=EndBandagingFailed"))
                {
                    _TrueGear.Play("BandageCancel");
                }
            });
        }
        BandageLeaveEnd(__state);
        return __exception;
    }

    #endregion

    #region Confirmed oral medicine consumption

    private sealed class MedicineUseSnapshot
    {
        internal PlayerBase Player;
        internal string Item;
        internal int ItemId;
        internal float UsesBefore;
        internal bool Completed;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(BNG.Food), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static void Medicine_Food_Prefix(BNG.Food __instance, Collider other, out MedicineUseSnapshot __state)
    {
        MedicineUseSnapshot state = null;
        Safe("Medicine.Consumption.Before", () =>
        {
            // Syringes also touch the mouth to remove their caps. Only the
            // Antirad pill branch is oral consumption in this game version.
            if (__instance == null || other == null || !other.CompareTag("Mouth") ||
                !__instance.Antirad || !__instance.ReadyToUse || __instance.PlayerBase == null) return;
            float uses = __instance.CountOfUse;
            if (!float.IsFinite(uses) || uses <= 0f) return;
            state = new MedicineUseSnapshot
            {
                Player = __instance.PlayerBase, Item = ObjectName(__instance),
                ItemId = __instance.GetInstanceID(), UsesBefore = uses
            };
        });
        __state = state;
    }

    private static void MedicineComplete(BNG.Food source, MedicineUseSnapshot state, bool completed)
    {
        if (state == null || state.Completed) return;
        state.Completed = true;
        if (!completed) return;
        Safe("Medicine.Consumption.After", () =>
        {
            if (source == null || state.Player == null) return;
            float remaining = source.CountOfUse;
            // Pill visibility changes before the native success checks, and
            // 'used' changes later in Update. The dose decrease confirms use.
            if (!float.IsFinite(remaining) || remaining >= state.UsesBefore) return;
            if (Emit("Player.TakeMedicine", state.Player,
                $"item={state.Item}; itemId={state.ItemId}; medicine=Antirad; " +
                $"usesBefore={Float(state.UsesBefore)}; usesAfter={Float(remaining)}; " +
                "confirmedBy=Food.CountOfUseDecrease; feedback=Eat"))
                _TrueGear.Play("Eat");
        });
    }

    [HarmonyFinalizer, HarmonyPatch(typeof(BNG.Food), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static Exception Medicine_Food_Finalizer(BNG.Food __instance, Exception __exception, MedicineUseSnapshot __state)
    {
        MedicineComplete(__instance, __state, __exception == null);
        return __exception;
    }

    #endregion

    #region Confirmed player food consumption

    // OnTriggerEnter supplies item/hand context only. A completed IncreaseHunger
    // call is the evidence of consumption, including a bite at full hunger.
    private sealed class FoodEatScope
    {
        internal FoodEatScope Parent;
        internal PlayerBase Player;
        internal int PlayerId;
        internal string Item;
        internal int ItemId;
        internal string Hand;
        internal string Category;
        internal string Product;
        internal float HungerBefore;
        internal int PiecesBefore;
        internal Func<int> ReadPieces;
        internal int ConfirmedBites;
        internal bool Completed;
    }

    private sealed class FoodEatCall
    {
        internal FoodEatScope Contact;
        internal float HungerBefore;
    }

    [ThreadStatic] private static FoodEatScope currentFoodEatScope;

    private static FoodEatScope FoodBeginContact(Component item, Collider other, PlayerBase player,
        string category, Func<int> readPieces = null)
    {
        FoodEatScope result = null;
        Safe("Food.Consumption.Begin", () =>
        {
            CheckScene();
            if (item == null || player == null || other == null || !other.CompareTag("Mouth")) return;
            while (currentFoodEatScope != null && currentFoodEatScope.Completed)
                currentFoodEatScope = currentFoodEatScope.Parent;
            result = new FoodEatScope
            {
                Parent = currentFoodEatScope, Player = player, PlayerId = player.GetInstanceID(),
                Item = ObjectName(item), ItemId = item.GetInstanceID(), Hand = ItemHand(item),
                Category = category, HungerBefore = player.hunger,
                ReadPieces = readPieces, PiecesBefore = readPieces != null ? readPieces() : -1
            };
            currentFoodEatScope = result;
        });
        return result;
    }

    private static void FoodEndContact(FoodEatScope state, bool completed)
    {
        if (state == null || state.Completed) return;
        state.Completed = true;
        if (ReferenceEquals(currentFoodEatScope, state)) currentFoodEatScope = state.Parent;
        if (!completed || state.ConfirmedBites == 0) return;
        Safe("Food.Consumption.End", () =>
        {
            if (state.Player == null) return;
            float after = state.Player.hunger;
            if (!float.IsFinite(state.HungerBefore) || !float.IsFinite(after)) return;
            int remaining = state.ReadPieces != null ? state.ReadPieces() : -1;
            string pieces = state.PiecesBefore >= 0 && remaining >= 0
                ? $", piecesBefore={state.PiecesBefore}, piecesAfter={remaining}" : "";
            if (Emit("Player.Eat", state.Player,
                $"item={state.Item}, itemId={state.ItemId}, product={state.Product ?? "Unknown"}, " +
                $"foodType={state.Category}, hand={state.Hand}, bites={state.ConfirmedBites}, " +
                $"hungerBefore={Float(state.HungerBefore)}, hungerAfter={Float(after)}, " +
                $"hungerDelta={Float(after - state.HungerBefore)}{pieces}, confirmedBy=IncreaseHunger"))
                _TrueGear.Play("Eat");
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(PlayerBase), "IncreaseHunger", new[] { typeof(int), typeof(bool), typeof(string) })]
    private static void Food_IncreaseHunger_Prefix(PlayerBase __instance, out FoodEatCall __state)
    {
        FoodEatCall captured = null;
        Safe("Food.IncreaseHunger.Before", () =>
        {
            if (__instance == null) return;
            FoodEatScope contact = currentFoodEatScope;
            if (contact != null && (contact.Completed || contact.PlayerId != __instance.GetInstanceID())) contact = null;
            if (contact == null) return;
            captured = new FoodEatCall { Contact = contact, HungerBefore = __instance.hunger };
        });
        __state = captured;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "IncreaseHunger", new[] { typeof(int), typeof(bool), typeof(string) })]
    private static void Food_IncreaseHunger_Postfix(PlayerBase __instance, string product, FoodEatCall __state)
    {
        if (__state == null) return;
        Safe("Food.IncreaseHunger", () =>
        {
            float after = __instance.hunger;
            if (!float.IsFinite(__state.HungerBefore) || !float.IsFinite(after)) return;
            if (__state.Contact != null && !__state.Contact.Completed)
            {
                __state.Contact.Product = product;
                __state.Contact.ConfirmedBites++;
                return;
            }
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(FoodNew), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static void Food_FoodNew_Prefix(FoodNew __instance, Collider other, out FoodEatScope __state) =>
        __state = FoodBeginContact(__instance, other, __instance.PlayerBase, "FoodNew",
            () => __instance != null ? __instance.currentPiece : -1);

    [HarmonyFinalizer, HarmonyPatch(typeof(FoodNew), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static Exception Food_FoodNew_Finalizer(Exception __exception, FoodEatScope __state)
    {
        FoodEndContact(__state, __exception == null);
        return __exception;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(CannedFood), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static void Food_CannedFood_Prefix(CannedFood __instance, Collider other, out FoodEatScope __state) =>
        __state = FoodBeginContact(__instance, other, __instance.PlayerBase, "CannedFood",
            () => __instance != null ? __instance.currentPiece : -1);

    [HarmonyFinalizer, HarmonyPatch(typeof(CannedFood), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static Exception Food_CannedFood_Finalizer(Exception __exception, FoodEatScope __state)
    {
        FoodEndContact(__state, __exception == null);
        return __exception;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(FoodPiece), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static void Food_FoodPiece_Prefix(FoodPiece __instance, Collider other, out FoodEatScope __state) =>
        __state = FoodBeginContact(__instance, other, __instance.PlayerBase, "FoodPiece");

    [HarmonyFinalizer, HarmonyPatch(typeof(FoodPiece), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static Exception Food_FoodPiece_Finalizer(Exception __exception, FoodEatScope __state)
    {
        FoodEndContact(__state, __exception == null);
        return __exception;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Cracker), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static void Food_Cracker_Prefix(Cracker __instance, Collider other, out FoodEatScope __state) =>
        __state = FoodBeginContact(__instance, other, __instance.PlayerBase, "Cracker");

    [HarmonyFinalizer, HarmonyPatch(typeof(Cracker), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static Exception Food_Cracker_Finalizer(Exception __exception, FoodEatScope __state)
    {
        FoodEndContact(__state, __exception == null);
        return __exception;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(CracksPack), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static void Food_CracksPack_Prefix(CracksPack __instance, Collider other, out FoodEatScope __state) =>
        __state = FoodBeginContact(__instance, other, __instance.playerBase, "CracksPack",
            () => __instance != null ? __instance.CurrentCrackersCount : -1);

    [HarmonyFinalizer, HarmonyPatch(typeof(CracksPack), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static Exception Food_CracksPack_Finalizer(Exception __exception, FoodEatScope __state)
    {
        FoodEndContact(__state, __exception == null);
        return __exception;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Ladle), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static void Food_Ladle_Prefix(Ladle __instance, Collider other, out FoodEatScope __state) =>
        __state = FoodBeginContact(__instance, other, __instance.PlayerBase, "Soup",
            () => __instance != null ? (__instance.Full ? 1 : 0) : -1);

    [HarmonyFinalizer, HarmonyPatch(typeof(Ladle), "OnTriggerEnter", new[] { typeof(Collider) })]
    private static Exception Food_Ladle_Finalizer(Exception __exception, FoodEatScope __state)
    {
        FoodEndContact(__state, __exception == null);
        return __exception;
    }

    #endregion

    #region Confirmed player drink consumption

    // The native Mouth branch reduces currentWaterLevel and reports the product
    // to IncreaseThirst. Require both observations: filling, pouring, merely
    // touching the mouth and empty bottles cannot produce Player.Drink.
    private sealed class DrinkScope
    {
        internal DrinkScope Parent;
        internal WaterFlask Bottle;
        internal PlayerBase Player;
        internal int PlayerId;
        internal string Item;
        internal int ItemId;
        internal string Hand;
        internal string DrinkType;
        internal float LevelBefore;
        internal float ThirstBefore;
        internal readonly HashSet<string> Products = new(StringComparer.Ordinal);
        internal int Confirmations;
        internal bool Completed;
    }

    [ThreadStatic] private static DrinkScope currentDrinkScope;

    private static string DrinkType(WaterFlask bottle)
    {
        if (bottle.Beer) return "Beer";
        if (bottle.Vodka) return "Vodka";
        if (bottle.EnergyDrink) return "EnergyDrink";
        if (bottle.Kvass) return "Kvass";
        if (bottle.Moonshine) return "Moonshine";
        if (bottle.CondensedMilk) return "CondensedMilk";
        if (bottle.Milk) return "Milk";
        if (bottle.Juice) return "Juice";
        if (bottle.Water) return "Water";
        return "Unknown";
    }

    private static DrinkScope DrinkBeginContact(WaterFlask bottle, Collider other)
    {
        DrinkScope result = null;
        Safe("Drink.Consumption.Begin", () =>
        {
            CheckScene();
            if (bottle == null || other == null || !other.CompareTag("Mouth") ||
                !bottle.isBottleOpen || bottle.PlayerBase == null) return;
            float level = bottle.currentWaterLevel;
            if (!float.IsFinite(level) || level <= 0f) return;
            while (currentDrinkScope != null && currentDrinkScope.Completed)
                currentDrinkScope = currentDrinkScope.Parent;
            var player = bottle.PlayerBase;
            result = new DrinkScope
            {
                Parent = currentDrinkScope, Bottle = bottle, Player = player,
                PlayerId = player.GetInstanceID(), Item = ObjectName(bottle),
                ItemId = bottle.GetInstanceID(), Hand = ItemHand(bottle),
                DrinkType = DrinkType(bottle), LevelBefore = level,
                ThirstBefore = player.thirst
            };
            currentDrinkScope = result;
        });
        return result;
    }

    private static void DrinkEndContact(DrinkScope state, bool completed)
    {
        if (state == null || state.Completed) return;
        state.Completed = true;
        if (ReferenceEquals(currentDrinkScope, state)) currentDrinkScope = state.Parent;
        if (!completed || state.Confirmations == 0) return;
        Safe("Drink.Consumption.End", () =>
        {
            if (state.Bottle == null || state.Player == null) return;
            float levelAfter = state.Bottle.currentWaterLevel;
            float thirstAfter = state.Player.thirst;
            if (!float.IsFinite(levelAfter) || !float.IsFinite(state.ThirstBefore) ||
                !float.IsFinite(thirstAfter) || levelAfter >= state.LevelBefore) return;
            if (Emit("Player.Drink", state.Player,
                $"item={state.Item}, itemId={state.ItemId}, drinkType={state.DrinkType}, " +
                $"products={string.Join("+", state.Products)}, hand={state.Hand}, sips=1, " +
                $"liquidBefore={Float(state.LevelBefore)}, liquidAfter={Float(levelAfter)}, " +
                $"liquidConsumed={Float(state.LevelBefore - levelAfter)}, " +
                $"thirstBefore={Float(state.ThirstBefore)}, thirstAfter={Float(thirstAfter)}, " +
                $"thirstDelta={Float(thirstAfter - state.ThirstBefore)}, " +
                $"confirmedBy=IncreaseThirst+LiquidDecrease, productCalls={state.Confirmations}"))
                _TrueGear.Play("Drink");
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(WaterFlask), "OnTriggerStay", new[] { typeof(Collider) })]
    private static void Drink_WaterFlask_OnTriggerStay_Prefix(WaterFlask __instance, Collider other, out DrinkScope __state) =>
        __state = DrinkBeginContact(__instance, other);

    [HarmonyFinalizer, HarmonyPatch(typeof(WaterFlask), "OnTriggerStay", new[] { typeof(Collider) })]
    private static Exception Drink_WaterFlask_OnTriggerStay_Finalizer(Exception __exception, DrinkScope __state)
    {
        DrinkEndContact(__state, __exception == null);
        return __exception;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerBase), "IncreaseThirst", new[] { typeof(string) })]
    private static void Drink_IncreaseThirst_Postfix(PlayerBase __instance, string product)
    {
        Safe("Drink.IncreaseThirst", () =>
        {
            DrinkScope state = currentDrinkScope;
            if (state == null || state.Completed || __instance == null ||
                state.PlayerId != __instance.GetInstanceID()) return;
            state.Products.Add(product ?? "Unknown");
            state.Confirmations++;
        });
    }

    #endregion

    #region Dog petting

    // Dog petting is a serialized UnityEvent: a grab may immediately release
    // the head, and its release event invokes DogMouth.Scratch. Keep the hand
    // only for the duration of that event dispatch, including nested callbacks.
    private sealed class DogPetDispatch
    {
        public string Hand;
        public string Callback;
    }

    private sealed class DogPetSnapshot
    {
        public int Total;
        public int Scratches;
        public string Hand;
        public string Callback;
    }

    [ThreadStatic]
    private static DogPetDispatch dogPetDispatch;

    [HarmonyPrefix, HarmonyPatch(typeof(GrabbableUnityEvents), "OnGrab", new Type[] { typeof(Grabber) })]
    private static void DogPet_GrabDispatch_Prefix(Grabber __0, out DogPetDispatch __state)
    {
        __state = dogPetDispatch;
        Safe("DogPet.GrabDispatch", () => dogPetDispatch = new DogPetDispatch
        {
            Hand = __0 == null ? "Unknown" : __0.HandSide.ToString(),
            Callback = "GrabbableUnityEvents.OnGrab"
        });
    }

    [HarmonyFinalizer, HarmonyPatch(typeof(GrabbableUnityEvents), "OnGrab", new Type[] { typeof(Grabber) })]
    private static void DogPet_GrabDispatch_Finalizer(DogPetDispatch __state)
        => dogPetDispatch = __state;

    [HarmonyPrefix, HarmonyPatch(typeof(GrabbableUnityEvents), "OnRelease")]
    private static void DogPet_ReleaseDispatch_Prefix(GrabbableUnityEvents __instance, out DogPetDispatch __state)
    {
        __state = dogPetDispatch;
        Safe("DogPet.ReleaseDispatch", () => dogPetDispatch = new DogPetDispatch
        {
            // thisGrabber is written by the real OnGrab before invoking events.
            // It remains available when DropHoldingItem triggers nested release.
            Hand = __instance.thisGrabber != null ? __instance.thisGrabber.HandSide.ToString() :
                   dogPetDispatch?.Hand ?? "Unknown",
            Callback = "GrabbableUnityEvents.OnRelease"
        });
    }

    [HarmonyFinalizer, HarmonyPatch(typeof(GrabbableUnityEvents), "OnRelease")]
    private static void DogPet_ReleaseDispatch_Finalizer(DogPetDispatch __state)
        => dogPetDispatch = __state;

    [HarmonyPrefix, HarmonyPatch(typeof(DogMouth), "Scratch")]
    private static void DogPet_Scratch_Prefix(DogMouth __instance, out DogPetSnapshot __state)
    {
        DogPetSnapshot snapshot = null;
        Safe("DogMouth.Scratch.Capture", () => snapshot = new DogPetSnapshot
        {
            Total = PlayerPrefs.GetInt("DogScratches", 0),
            Scratches = __instance.Scratchings,
            Hand = dogPetDispatch?.Hand ?? "Unknown",
            Callback = dogPetDispatch?.Callback ?? "DogMouth.Scratch"
        });
        __state = snapshot;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(DogMouth), "Scratch")]
    private static void DogPet_Scratch_Postfix(DogMouth __instance, DogPetSnapshot __state)
    {
        if (__state == null) return;
        Safe("DogMouth.Scratch", () =>
        {
            int total = PlayerPrefs.GetInt("DogScratches", 0);
            int scratches = __instance.Scratchings;
            // Scratch can return early while the dog cannot accept petting.
            // The native success path increments this counter once per pet.
            if (total == __state.Total && scratches == __state.Scratches) return;
            if (Emit("Dog.Petted", __instance,
                $"hand={__state.Hand}; countBefore={__state.Total}; countAfter={total}; " +
                $"callback={__state.Callback}; evidence={(total != __state.Total ? "DogScratches incremented" : "Scratchings changed")}"))
                foreach (string hand in EventHands(__state.Hand)) _TrueGear.Play(hand + "PetDog");
        });
    }

    #endregion

    #region Environment events

    // These are observation logs only. No patch changes game state or plays haptics.
    private static string EnvironmentLocation(Component source)
    {
        Vector3 position = source.transform.position;
        return $"position=({Float(position.x)},{Float(position.y)},{Float(position.z)}); distanceToPlayer={DistanceToPlayer(source)}";
    }

    private sealed class EnvironmentStateSnapshot
    {
        internal bool Value;
    }

    private static EnvironmentStateSnapshot EnvironmentCapture(string hook, Func<bool> read)
    {
        EnvironmentStateSnapshot result = null;
        Safe(hook, () => result = new EnvironmentStateSnapshot { Value = read() });
        return result;
    }

    // LandMine.OnTriggerEnter sets exploded before calling Explosion. Track
    // successful effects by the actual mine, including its trigger components.
    private static readonly HashSet<int> LandMineExplosionsLogged = new();

    [HarmonyPrefix, HarmonyPatch(typeof(TNT), "Explode")]
    private static void TNT_Explode_Prefix(TNT __instance, out EnvironmentStateSnapshot __state) =>
        __state = EnvironmentCapture("TNT.Explode.Before", () => __instance.exploded);

    [HarmonyPostfix, HarmonyPatch(typeof(TNT), "Explode")]
    private static void TNT_Explode_Postfix(TNT __instance, EnvironmentStateSnapshot __state)
    {
        Safe("TNT.Explode", () =>
        {
            if (Emit("TNT.Explode", __instance,
                $"exploded={__instance.exploded}; impactGrenade={__instance.ImpactGrenade}; {EnvironmentLocation(__instance)}"))
            {
                if (__state != null && !__state.Value && __instance.exploded) _TrueGear.Play("GrenadeExplosion");
            }
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(LandMine), "Explosion")]
    private static void LandMine_Explosion_Postfix(LandMine __instance)
    {
        Safe("LandMine.Explosion", () =>
        {
            // A separate trigger component can refer to the actual mine.
            LandMine source = __instance.thisIsTrigger && __instance.mainMine != null
                ? __instance.mainMine : __instance;
            if (Emit("LandMine.Explosion", source,
                $"exploded={source.exploded}; activated={source.activated}; calledOnTrigger={__instance.thisIsTrigger}; {EnvironmentLocation(source)}"))
            {
                int id = source.GetInstanceID();
                if (!source.exploded) LandMineExplosionsLogged.Remove(id);
                else if (LandMineExplosionsLogged.Add(id)) _TrueGear.Play("LandMineExplosion");
            }
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(VOG), "Explode")]
    private static void VOG_Explode_Prefix(VOG __instance, out EnvironmentStateSnapshot __state) =>
        __state = EnvironmentCapture("VOG.Explode.Before", () => __instance.Exploded);

    [HarmonyPostfix, HarmonyPatch(typeof(VOG), "Explode")]
    private static void VOG_Explode_Postfix(VOG __instance, EnvironmentStateSnapshot __state)
    {
        Safe("VOG.Explode", () =>
        {
            if (Emit("VOG.Explode", __instance,
                $"exploded={__instance.Exploded}; {EnvironmentLocation(__instance)}"))
            {
                if (__state != null && !__state.Value && __instance.Exploded) _TrueGear.Play("GrenadeLauncherExplosion");
            }
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Molotov), "Explode")]
    private static void Molotov_Explode_Prefix(Molotov __instance, out EnvironmentStateSnapshot __state) =>
        __state = EnvironmentCapture("Molotov.Explode.Before", () => __instance.exploded);

    [HarmonyPostfix, HarmonyPatch(typeof(Molotov), "Explode")]
    private static void Molotov_Explode_Postfix(Molotov __instance, EnvironmentStateSnapshot __state)
    {
        Safe("Molotov.Explode", () =>
        {
            if (Emit("Molotov.Explode", __instance,
                $"exploded={__instance.exploded}; playerBurnDamageUnconfirmed=true; {EnvironmentLocation(__instance)}"))
            {
                if (__state != null && !__state.Value && __instance.exploded) _TrueGear.Play("MolotovExplosion");
            }
        });
    }

    // Crushing is the effect. DestructObject only performs its delayed cleanup.
    [HarmonyPostfix, HarmonyPatch(typeof(BNG.Bomb), "Crushing")]
    private static void Bomb_Crushing_Postfix(BNG.Bomb __instance)
    {
        Safe("BNG.Bomb.Crushing", () =>
        {
            if (!Sample(__instance, "BNG.Bomb.Crushing", 0.5f)) return;
            if (Emit("Candidate.BNG.Bomb.Crushing", __instance,
                $"exploded={__instance.Exploded}; barrelHealth={Float(__instance.BarrelHealth)}; explosionUnconfirmed=true; {EnvironmentLocation(__instance)}"))
                _TrueGear.Play("BombCrushingCalled");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(BNG.Bomb), "DestructObject")]
    private static void Bomb_DestructObject_Postfix(BNG.Bomb __instance)
    {
        Safe("BNG.Bomb.DestructObject", () =>
        {
            if (!Sample(__instance, "BNG.Bomb.DestructObject", 0.5f)) return;
            Emit("Candidate.BNG.Bomb.DestructObject", __instance,
                $"exploded={__instance.Exploded}; barrelHealth={Float(__instance.BarrelHealth)}; explosionUnconfirmed=true; {EnvironmentLocation(__instance)}");
        });
    }

    // The numbered methods do not provide a direction argument or establish left/right.
    [HarmonyPostfix, HarmonyPatch(typeof(WhistlingBullets), "Whistle")]
    private static void WhistlingBullets_Whistle_Postfix(WhistlingBullets __instance)
    {
        Safe("WhistlingBullets.Whistle", () =>
        {
            if (Emit("WhistlingBullets.Whistle", __instance,
                $"direction=unknown; playerOwnershipUnconfirmed=true; {EnvironmentLocation(__instance)}", 0.05f))
                _TrueGear.Play("BulletFlyBy");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(WhistlingBullets), "Whistle2")]
    private static void WhistlingBullets_Whistle2_Postfix(WhistlingBullets __instance)
    {
        Safe("WhistlingBullets.Whistle2", () =>
        {
            if (Emit("WhistlingBullets.Whistle2", __instance,
                $"direction=unknown; playerOwnershipUnconfirmed=true; {EnvironmentLocation(__instance)}", 0.05f))
                _TrueGear.Play("BulletFlyBy");
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(HeadLight), "EMAnomalyEnter")]
    private static void HeadLight_EMAnomalyEnter_Prefix(HeadLight __instance, out EnvironmentStateSnapshot __state) =>
        __state = EnvironmentCapture("HeadLight.EMAnomalyEnter.Before", () => __instance.InAnomaly);

    [HarmonyPostfix, HarmonyPatch(typeof(HeadLight), "EMAnomalyEnter")]
    private static void HeadLight_EMAnomalyEnter_Postfix(HeadLight __instance, EnvironmentStateSnapshot __state)
    {
        Safe("HeadLight.EMAnomalyEnter", () =>
        {
            if (Emit("HeadLight.EMAnomalyEnter", __instance,
                $"inAnomaly={__instance.InAnomaly}; deviceInterferenceOnly=true"))
            {
                if (__state != null && !__state.Value && __instance.InAnomaly) _TrueGear.Play("EMAnomalyEnter");
            }
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(HeadLight), "EMAnomalyExit")]
    private static void HeadLight_EMAnomalyExit_Prefix(HeadLight __instance, out EnvironmentStateSnapshot __state) =>
        __state = EnvironmentCapture("HeadLight.EMAnomalyExit.Before", () => __instance.InAnomaly);

    [HarmonyPostfix, HarmonyPatch(typeof(HeadLight), "EMAnomalyExit")]
    private static void HeadLight_EMAnomalyExit_Postfix(HeadLight __instance, EnvironmentStateSnapshot __state)
    {
        Safe("HeadLight.EMAnomalyExit", () =>
        {
            if (Emit("HeadLight.EMAnomalyExit", __instance,
                $"inAnomaly={__instance.InAnomaly}; deviceInterferenceOnly=true"))
            {
                if (__state != null && __state.Value && !__instance.InAnomaly) _TrueGear.Play("EMAnomalyExit");
            }
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(PanicEvent), "StartPanicEvent")]
    private static void PanicEvent_StartPanicEvent_Prefix(PanicEvent __instance, out EnvironmentStateSnapshot __state) =>
        __state = EnvironmentCapture("PanicEvent.StartPanicEvent.Before", () => __instance.EventStarted);

    [HarmonyPostfix, HarmonyPatch(typeof(PanicEvent), "StartPanicEvent")]
    private static void PanicEvent_StartPanicEvent_Postfix(PanicEvent __instance, EnvironmentStateSnapshot __state)
    {
        Safe("PanicEvent.StartPanicEvent", () =>
        {
            if (Emit("PanicEvent.StartPanicEvent", __instance,
                $"eventStarted={__instance.EventStarted}; {EnvironmentLocation(__instance)}"))
            {
                if (__state != null && !__state.Value && __instance.EventStarted) _TrueGear.Play("PanicStart");
            }
        });
    }

    [HarmonyPrefix, HarmonyPatch(typeof(PanicEventChapter2), "StartPanicEvent")]
    private static void PanicEventChapter2_StartPanicEvent_Prefix(PanicEventChapter2 __instance, out EnvironmentStateSnapshot __state) =>
        __state = EnvironmentCapture("PanicEventChapter2.StartPanicEvent.Before", () => __instance.EventStarted);

    [HarmonyPostfix, HarmonyPatch(typeof(PanicEventChapter2), "StartPanicEvent")]
    private static void PanicEventChapter2_StartPanicEvent_Postfix(PanicEventChapter2 __instance, EnvironmentStateSnapshot __state)
    {
        Safe("PanicEventChapter2.StartPanicEvent", () =>
        {
            if (Emit("PanicEventChapter2.StartPanicEvent", __instance,
                $"eventStarted={__instance.EventStarted}; eventEnded={__instance.EventEnded}; {EnvironmentLocation(__instance)}"))
            {
                if (__state != null && !__state.Value && __instance.EventStarted) _TrueGear.Play("PanicStart");
            }
        });
    }

    // Observe one shake layer only. A shake can accompany an explosion already logged above.
    [HarmonyPostfix, HarmonyPatch(typeof(ScreenShakeVR), "Shake")]
    private static void ScreenShakeVR_Shake_Postfix(ScreenShakeVR __instance,
        float magnitude, float length, float exponent)
    {
        Safe("ScreenShakeVR.Shake", () =>
        {
            if (Emit("Observation.ScreenShakeVR.Shake", __instance,
                $"magnitude={Float(magnitude)}; length={Float(length)}; exponent={Float(exponent)}; mayOverlapExplosion=true; observationOnly=true", 0.05f))
                _TrueGear.Play("WorldShake");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(destructibleLamp), "Screamer")]
    private static void DestructibleLamp_Screamer_Postfix(destructibleLamp __instance)
    {
        Safe("destructibleLamp.Screamer", () =>
        {
            if (Emit("Candidate.destructibleLamp.Screamer", __instance,
                $"effectPlaybackUnconfirmed=true; {EnvironmentLocation(__instance)}", 1f))
                _TrueGear.Play("LampScreamerCalled");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(ZakharichHallucination), "SpawnShadow")]
    private static void ZakharichHallucination_SpawnShadow_Postfix(ZakharichHallucination __instance)
    {
        Safe("ZakharichHallucination.SpawnShadow", () =>
        {
            if (Emit("Candidate.ZakharichHallucination.SpawnShadow", __instance,
                $"shadowActive={__instance.shadowActive}; playerSawShadowUnconfirmed=true", 0.5f))
                _TrueGear.Play("HallucinationSpawnShadowCalled");
        });
    }

    [HarmonyPostfix, HarmonyPatch(typeof(ZakharichHallucination), "HideShadow")]
    private static void ZakharichHallucination_HideShadow_Postfix(ZakharichHallucination __instance)
    {
        Safe("ZakharichHallucination.HideShadow", () =>
        {
            if (Emit("Candidate.ZakharichHallucination.HideShadow", __instance,
                $"shadowActive={__instance.shadowActive}", 0.5f))
                _TrueGear.Play("HallucinationHideShadowCalled");
        });
    }

    #endregion
}
