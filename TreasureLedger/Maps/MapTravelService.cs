using System.Numerics;
using Dalamud.Game.ClientState.Aetherytes;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Map = Lumina.Excel.Sheets.Map;
using MapMarker = Lumina.Excel.Sheets.MapMarker;
using Mount = Lumina.Excel.Sheets.Mount;
using TreasureSpot = Lumina.Excel.Sheets.TreasureSpot;

namespace TreasureLedger.Maps;

public sealed unsafe class MapTravelService
{
    private readonly Configuration configuration;
    private readonly IClientState client;
    private readonly IAetheryteList aetherytes;
    private readonly IDataManager data;
    private readonly ICondition condition;
    private readonly IObjectTable objects;
    private readonly IChatGui chat;
    private readonly IPluginLog log;
    private readonly ICallGateSubscriber<bool> navigationReady;
    private readonly ICallGateSubscriber<Vector3, float, float, Vector3?> nearestPoint;
    private readonly ICallGateSubscriber<Vector3, bool, bool> moveTo;
    private readonly ICallGateSubscriber<bool> pathRunning;
    private readonly ICallGateSubscriber<bool> pathfinding;
    private Action? pendingStart;
    private MapLocation? destination;
    private Vector3? treasurePoint;
    private int landingAttempts;
    private MapTravelStage stage;
    private bool sawLoading;
    private DateTimeOffset expiresAt;
    private DateTimeOffset nextUpdate;

    public MapTravelService(Configuration configuration, IDalamudPluginInterface pluginInterface, IClientState client,
        IAetheryteList aetherytes, IDataManager data, ICondition condition, IObjectTable objects, IChatGui chat,
        IPluginLog log)
    {
        this.configuration = configuration;
        this.client = client;
        this.aetherytes = aetherytes;
        this.data = data;
        this.condition = condition;
        this.objects = objects;
        this.chat = chat;
        this.log = log;
        navigationReady = pluginInterface.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady");
        nearestPoint =
            pluginInterface.GetIpcSubscriber<Vector3, float, float, Vector3?>(
                "vnavmesh.Query.Mesh.NearestPointReachable");
        moveTo = pluginInterface.GetIpcSubscriber<Vector3, bool, bool>("vnavmesh.SimpleMove.PathfindAndMoveTo");
        pathRunning = pluginInterface.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning");
        pathfinding = pluginInterface.GetIpcSubscriber<bool>("vnavmesh.SimpleMove.PathfindInProgress");
    }

    private bool NavigationAvailable =>
        navigationReady.HasFunction && nearestPoint.HasFunction && moveTo.HasFunction && pathRunning.HasFunction &&
        pathfinding.HasFunction;

    public void Start(MapLocation? location = null)
    {
        Interlocked.Exchange(ref pendingStart, () => Begin(location));
    }

    public (uint Mount, string Name)[] GetUnlockedMounts()
    {
        if (!client.IsLoggedIn)
        {
            return [(0, "随机")];
        }

        var player = PlayerState.Instance();
        return
        [
            (0, "随机"),
            .. data.GetExcelSheet<Mount>()
                .Where(mount => mount.ModelChara.RowId != 0 && player->IsMountUnlocked(mount.RowId))
                .Select(mount => (mount.RowId, mount.Singular.ExtractText()))
        ];
    }

    private void Begin(MapLocation? location)
    {
        destination = null;
        treasurePoint = null;
        landingAttempts = 0;
        try
        {
            if (!client.IsLoggedIn || objects.LocalPlayer is null || condition[ConditionFlag.BetweenAreas] ||
                condition[ConditionFlag.BetweenAreas51])
            {
                Stop("请在地图载入完成后使用前往。");
                return;
            }

            if (location is null)
            {
                var map = AgentMap.Instance();
                if (map->FlagMarkerCount == 0)
                {
                    Stop("请先设置地图旗标。");
                    return;
                }

                var flag = map->FlagMapMarkers[0];
                location = new MapLocation(flag.TerritoryId, flag.MapId, string.Empty,
                    new Vector3(flag.XFloat, 0, flag.YFloat), default);
            }

            if (configuration.NavigateAfterTeleport)
            {
                if (!NavigationAvailable)
                {
                    Stop("自动寻路需要安装并启用 vnavmesh。");
                    return;
                }

                if (pathRunning.InvokeFunc() || pathfinding.InvokeFunc())
                {
                    Stop("vnavmesh 正在寻路，请停止后再前往新的位置。");
                    return;
                }
            }

            var sameMap = client.TerritoryType == location.Territory && client.MapId == location.Map;
            var telepo = Telepo.Instance();
            telepo->UpdateAetheryteList();
            var aetheryte = FindAetheryte(location, sameMap ? objects.LocalPlayer.Position : null);
            if (sameMap && aetheryte is null)
            {
                if (!configuration.NavigateAfterTeleport)
                {
                    return;
                }

                destination = location;
                stage = MapTravelStage.WaitingForNavigation;
                expiresAt = DateTimeOffset.UtcNow.AddMinutes(2);
                nextUpdate = DateTimeOffset.UtcNow;
                return;
            }

            if (aetheryte is null)
            {
                Stop("目标地图中没有可传送的已解锁水晶。");
                return;
            }

            MapTracker.SetFlag(location);
            if (!telepo->Teleport(aetheryte.AetheryteId, aetheryte.SubIndex))
            {
                Stop("当前无法传送，请确认角色状态与传送费用。");
                return;
            }

            if (!configuration.NavigateAfterTeleport)
            {
                return;
            }

            destination = location;
            stage = MapTravelStage.Teleporting;
            sawLoading = false;
            expiresAt = DateTimeOffset.UtcNow.AddSeconds(60);
        }
        catch (Exception exception)
        {
            log.Error(exception, "开始前往宝图位置时出错");
            Stop("前往失败，详情见插件日志。");
        }
    }

    public void Update()
    {
        Interlocked.Exchange(ref pendingStart, null)?.Invoke();
        if (destination is not
            {
            } target)
        {
            return;
        }

        try
        {
            var now = DateTimeOffset.UtcNow;
            if (now >= expiresAt)
            {
                Stop("等待传送或寻路超时，请重新点击前往。");
                return;
            }

            if (!configuration.NavigateAfterTeleport)
            {
                destination = null;
                return;
            }

            var loading = condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51];
            if (stage == MapTravelStage.Teleporting)
            {
                sawLoading |= loading;
                if (!sawLoading || loading || !client.IsLoggedIn || objects.LocalPlayer is null)
                {
                    return;
                }

                stage = MapTravelStage.WaitingForNavigation;
                expiresAt = now.AddMinutes(2);
                nextUpdate = now.AddMilliseconds(250);
                return;
            }

            if (!client.IsLoggedIn || objects.LocalPlayer is null || loading ||
                client.TerritoryType != target.Territory || client.MapId != target.Map)
            {
                Stop("当前位置与前往目标不一致，自动寻路已停止。");
                return;
            }

            if (condition[ConditionFlag.InCombat] || condition[ConditionFlag.Unconscious])
            {
                Stop("当前角色状态无法自动寻路。");
                return;
            }

            if (now < nextUpdate)
            {
                return;
            }

            nextUpdate = now.AddMilliseconds(250);
            if (!NavigationAvailable)
            {
                Stop("自动寻路需要安装并启用 vnavmesh。");
                return;
            }

            if (!navigationReady.InvokeFunc() || condition[ConditionFlag.Casting] ||
                condition[ConditionFlag.MountOrOrnamentTransition])
            {
                return;
            }

            if (pathRunning.InvokeFunc() || pathfinding.InvokeFunc())
            {
                Stop("vnavmesh 已开始其他寻路，当前前往已停止。");
                return;
            }

            if (!condition[ConditionFlag.Mounted])
            {
                if (stage == MapTravelStage.Mounting)
                {
                    return;
                }

                var mount = configuration.TravelMount;
                if (mount != 0 && !PlayerState.Instance()->IsMountUnlocked(mount))
                {
                    Stop("尚未解锁所选坐骑，请在设置中重新选择。");
                    return;
                }

                var actionType = mount == 0 ? ActionType.GeneralAction : ActionType.Mount;
                var action = mount == 0 ? MOUNT_ROULETTE_ACTION : mount;
                var actions = ActionManager.Instance();
                if (actions->GetActionStatus(actionType, action) != 0)
                {
                    return;
                }

                if (!actions->UseAction(actionType, action))
                {
                    Stop("当前无法召唤坐骑，自动寻路已停止。");
                    return;
                }

                stage = MapTravelStage.Mounting;
                expiresAt = now.AddSeconds(15);
                return;
            }

            if (treasurePoint is null)
            {
                MapTracker.SetFlag(target);
                var center = target.Position;
                if (!target.HasHeight)
                {
                    Vector3? matched = null;
                    foreach (var spot in data.GetSubrowExcelSheet<TreasureSpot>().Flatten())
                    {
                        if (spot.Location.ValueNullable is not
                            {
                            } location || location.Territory.RowId != target.Territory ||
                            location.Map.RowId != target.Map)
                        {
                            continue;
                        }

                        var position = new Vector3(location.X, location.Y, location.Z);
                        var distance = Vector2.DistanceSquared(new Vector2(center.X, center.Z),
                            new Vector2(position.X, position.Z));
                        if (!float.IsFinite(distance) || distance > MAX_MAP_MATCH_DISTANCE * MAX_MAP_MATCH_DISTANCE)
                        {
                            continue;
                        }

                        if (matched is
                            {
                            } previous && previous != position)
                        {
                            Stop("该坐标附近有多个宝藏点，请将旗标设置得更准确。");
                            return;
                        }

                        matched = position;
                    }

                    if (matched is not
                        {
                        } treasure)
                    {
                        Stop("未找到该坐标对应的宝藏点，请核对旗标位置。");
                        return;
                    }

                    center = treasure;
                }

                if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(center.Z))
                {
                    Stop("宝藏坐标无效，自动寻路已停止。");
                    return;
                }

                treasurePoint = center;
                log.Debug(
                    $"宝藏位置确认：territory={target.Territory}; map={target.Map}; flag={target.Position}; treasure={center}");
            }

            var point = FindLandingPoint(treasurePoint.Value);
            if (point is null)
            {
                if (++landingAttempts >= 8)
                {
                    Stop("宝藏附近未找到范围内的可落地点。");
                }

                return;
            }

            if (!moveTo.InvokeFunc(point.Value, true))
            {
                log.Warning($"vnavmesh 拒绝寻路请求：territory={target.Territory}; map={target.Map}; point={point.Value}");
                Stop("vnavmesh 无法接受此次寻路请求。");
                return;
            }

            destination = null;
        }
        catch (Exception exception)
        {
            log.Error(exception, "前往宝图位置时出错");
            Stop("自动寻路失败，详情见插件日志。");
        }
    }

    private Vector3? FindLandingPoint(Vector3 center)
    {
        var angle = Random.Shared.NextSingle() * MathF.Tau;
        var radius = MathF.Sqrt(Random.Shared.NextSingle() *
                                (MAX_TREASURE_DISTANCE * MAX_TREASURE_DISTANCE -
                                 MIN_LANDING_DISTANCE * MIN_LANDING_DISTANCE) +
                                MIN_LANDING_DISTANCE * MIN_LANDING_DISTANCE);
        var (sin, cos) = MathF.SinCos(angle);
        var requested = center + new Vector3(cos * radius, 0, sin * radius);
        var point = nearestPoint.InvokeFunc(requested, 1, MAX_TREASURE_DISTANCE);
        if (point is not
            {
            } landing)
        {
            return null;
        }

        var distance = Vector3.DistanceSquared(center, landing);
        if (!float.IsFinite(distance) || distance > MAX_TREASURE_DISTANCE * MAX_TREASURE_DISTANCE ||
            Vector2.DistanceSquared(new Vector2(center.X, center.Z), new Vector2(landing.X, landing.Z)) <
            MIN_LANDING_DISTANCE * MIN_LANDING_DISTANCE)
        {
            return null;
        }

        return landing;
    }

    private IAetheryteEntry? FindAetheryte(MapLocation location, Vector3? origin)
    {
        var map = data.GetExcelSheet<Map>().GetRow(location.Map);
        var markers = data.GetSubrowExcelSheet<MapMarker>().GetRow(map.MapMarkerRange);
        var scale = map.SizeFactor / 100f;
        var target = new Vector2(location.Position.X + map.OffsetX, location.Position.Z + map.OffsetY) * scale +
                     new Vector2(1024);
        var distance = float.MaxValue;
        if (origin is
            {
            } position)
        {
            var maxDistance = MathF.Max(0,
                Vector2.Distance(new Vector2(position.X, position.Z),
                    new Vector2(location.Position.X, location.Position.Z)) - 50) * scale;
            distance = maxDistance * maxDistance;
        }

        IAetheryteEntry? closest = null;
        foreach (var entry in aetherytes)
        {
            if (entry.TerritoryId != location.Territory || entry.IsSharedHouse || entry.IsApartment)
            {
                continue;
            }

            var aetheryte = entry.AetheryteData.Value;
            if (!aetheryte.IsAetheryte)
            {
                continue;
            }

            foreach (var marker in markers.Where(marker =>
                         marker.DataType == 3 && marker.DataKey.RowId == entry.AetheryteId))
            {
                var candidate = Vector2.DistanceSquared(new Vector2(marker.X, marker.Y), target);
                if (candidate >= distance)
                {
                    continue;
                }

                distance = candidate;
                closest = entry;
            }
        }

        return closest;
    }

    private void Stop(string message)
    {
        destination = null;
        chat.PrintError($"挖宝账本：{message}");
    }

    #region 常量

    private const uint MOUNT_ROULETTE_ACTION = 9;
    private const float MIN_LANDING_DISTANCE = 5;
    private const float MAX_TREASURE_DISTANCE = 25;
    private const float MAX_MAP_MATCH_DISTANCE = 50;

    #endregion
}
