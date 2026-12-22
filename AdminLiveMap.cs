using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Newtonsoft.Json;
using Oxide.Core;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Oxide.Plugins
{
    [Info("Admin Live Map", "Guerisse", "1.3.2")]
    [Description("Feeds the Admin Live Map web page over RCON: players, trails, deaths, bases, raids and the map image")]
    public class AdminLiveMap : RustPlugin
    {
        // Commands used by LiveMap.html over WebRCON:
        //   livemap.players                 online players, events, raids (every 2 s)
        //   livemap.sleepers                offline sleepers (only when changed)
        //   livemap.deaths <afterId>
        //   livemap.trails [steamId]
        //   livemap.bases
        //   livemap.heat <layer> <period>
        //   livemap.mapdata                 map image (cached)
        //   livemap.map [rerender]          for admins in the console
        // RCON and server console only; F1 console calls are ignored.

        private const float GridCell = 1024f / 7f;        // Rust grid squares are about 146.3 m
        private const float PlayersCacheSeconds = 1f;      // several open pages share one answer
        private const float TrailsCacheSeconds = 5f;
        private const float SleepersMinRebuildSeconds = 10f;
        private const float BasesCacheSeconds = 30f;
        private const float BasesCacheWhileScanningSeconds = 5f;
        private const float BaseScanTickSeconds = 0.2f;
        private const float BaseScanMinCycleSeconds = 60f; // measure all buildings at most once a minute
        private const float BaseScanIdleStopSeconds = 300f; // stop measuring when no page asked for 5 minutes
        private const float RerenderCooldownSeconds = 300f; // rendering pauses the server for a few seconds
        private const string DeathsFile = "AdminLiveMap/deaths";
        private const string MapFile = "AdminLiveMap/map";
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private Configuration _config;
        private readonly long _epoch = Now(); // trail times are stored as seconds since the plugin loaded
        private readonly Dictionary<ulong, List<TrailPoint>> _trails = new Dictionary<ulong, List<TrailPoint>>();
        private readonly List<ulong> _emptyTrails = new List<ulong>();
        private List<DeathRecord> _deaths = new List<DeathRecord>();
        private int _nextDeathId = 1;

        private readonly CachedReply _playersReply = new CachedReply();
        private readonly CachedReply _trailsReply = new CachedReply();
        private readonly CachedReply _sleepersReply = new CachedReply();
        private readonly CachedReply _basesReply = new CachedReply();
        private int _sleepersReplyVersion = -1;
        private string _mapReply;
        private float _lastRender = float.MinValue;

        // Bumped when sleepers change; the page only re-asks then.
        private int _sleepersVersion;
        private int _sleepersCount = -1;
        private ulong _sleepersHash;

        // Reused to avoid garbage
        private readonly StringBuilder _sb = new StringBuilder(64 * 1024);
        private readonly List<PlayerSnap> _snaps = new List<PlayerSnap>();
        private readonly Dictionary<ulong, ulong> _teamLeaders = new Dictionary<ulong, ulong>();
        private readonly HashSet<ulong> _seen = new HashSet<ulong>();

        // Base scanner (time-sliced)
        private readonly Dictionary<uint, BuildingInfo> _buildings = new Dictionary<uint, BuildingInfo>();
        private readonly Queue<uint> _scanQueue = new Queue<uint>();
        private readonly HashSet<uint> _scanIds = new HashSet<uint>();
        private readonly List<uint> _scanGone = new List<uint>();
        private Timer _scanTimer;
        private bool _scanRunning, _scanDoneOnce;
        private float _scanCycleStart = float.MinValue, _lastBasesRequest;


        private class CachedReply
        {
            public string Json;
            public float Time = float.MinValue;

            public bool Fresh(float maxAge) => Json != null && UnityEngine.Time.realtimeSinceStartup - Time < maxAge;

            public string Set(string json)
            {
                Json = json;
                Time = UnityEngine.Time.realtimeSinceStartup;
                return json;
            }
        }

        private struct TrailPoint
        {
            public int T;      // seconds since _epoch
            public float X, Z;
        }

        private struct PlayerSnap
        {
            public ulong Id, Team;
            public string Name, Mounted;
            public float X, Z, Heading, Health;
            public int Flags; // 1 = connected but not woken up yet, 2 = dead
            public int Connected; // seconds since this player connected
        }

        private struct BaseSnap
        {
            public ulong TcId, Owner, Team;
            public float X, Z, MinX, MaxX, MinZ, MaxZ;
            public int Blocks; // -1 = not measured yet
            public bool Extra; // a second cupboard in the same building
            public HashSet<ulong> Auth;
        }

        private class BuildingInfo
        {
            public float MinX, MaxX, MinZ, MaxZ;
            public int Blocks;
        }

        #region Configuration

        private class Configuration
        {
            [JsonProperty("Map image scale (0.5 = one pixel per 2 metres)")]
            public float MapScale = 0.5f;

            [JsonProperty("Map image ocean border (pixels)")]
            public int OceanMargin = 250;

            [JsonProperty("Trail point interval (seconds)")]
            public float TrailInterval = 5f;

            [JsonProperty("Trail minimum movement between points (metres)")]
            public float TrailMinMove = 3f;

            [JsonProperty("Keep trails for (minutes)")]
            public int TrailMinutes = 60;

            [JsonProperty("Max trail points sent at once (older points are thinned out above this)")]
            public int MaxTrailPoints = 20000;

            [JsonProperty("Keep deaths for (minutes)")]
            public int DeathMinutes = 120;

            [JsonProperty("Max deaths kept")]
            public int MaxDeaths = 500;

            [JsonProperty("Send sleepers to the page")]
            public bool SendSleepers = true;

            [JsonProperty("Send bases to the page")]
            public bool SendBases = true;

            [JsonProperty("Base scan time per step (milliseconds, 5 steps a second)")]
            public float ScanBudgetMs = 2f;

            [JsonProperty("Collect heatmap data")]
            public bool Heatmap = true;

            [JsonProperty("Heatmap squares across the map (changing it starts the heatmap from zero)")]
            public int HeatCells = 128;

            [JsonProperty("Heatmap activity counts players standing still")]
            public bool HeatCountIdle = false;

            [JsonProperty("Raid alerts (C4, satchels, beancans, rockets and explosive ammo at player bases)")]
            public bool RaidAlerts = true;

            [JsonProperty("A raid ends after this many minutes without explosions")]
            public float RaidQuietMinutes = 5f;

            public void Clamp()
            {
                MapScale = Mathf.Clamp(MapScale, 0.1f, 2f);
                OceanMargin = Mathf.Clamp(OceanMargin, 0, 1000);
                TrailInterval = Mathf.Clamp(TrailInterval, 1f, 60f);
                TrailMinMove = Mathf.Clamp(TrailMinMove, 0f, 100f);
                TrailMinutes = Mathf.Clamp(TrailMinutes, 0, 24 * 60);
                MaxTrailPoints = Mathf.Clamp(MaxTrailPoints, 1000, 500000);
                DeathMinutes = Mathf.Clamp(DeathMinutes, 0, 7 * 24 * 60);
                MaxDeaths = Mathf.Clamp(MaxDeaths, 0, 10000);
                ScanBudgetMs = Mathf.Clamp(ScanBudgetMs, 0.5f, 20f);
                HeatCells = Mathf.Clamp(HeatCells, 32, 256);
                RaidQuietMinutes = Mathf.Clamp(RaidQuietMinutes, 1f, 60f);
            }
        }

        protected override void LoadConfig()
        {
            base.LoadConfig();
            try
            {
                _config = Config.ReadObject<Configuration>();
                if (_config == null) throw new JsonException("empty");
                _config.Clamp();
                SaveConfig();
            }
            catch (Exception e)
            {
                PrintError($"The config file has an error ({e.Message}). Using default settings; fix or delete the file and reload.");
                _config = new Configuration();
            }
        }

        protected override void LoadDefaultConfig() => _config = new Configuration();

        protected override void SaveConfig() => Config.WriteObject(_config, true);

        #endregion

        #region Hooks

        private void OnServerInitialized()
        {
            LoadDeaths();
            LoadHeat();
            _started = true;
            FindEvents();

            timer.Every(_config.TrailInterval, SampleTrails);
            SampleTrails();
        }

        private void OnServerSave() => SaveHistory();

        private void Unload() => SaveHistory();

        // New save = wipe: reset the wipe heatmap.
        private void OnNewSave(string filename)
        {
            _heat = null;
            _heatWiped = true;
            TryWrite(HeatFile, new HeatData());
        }

        #endregion

        #region Data files

        // A file that exists but can't be read is never overwritten. Every save tries to read it again first.

        private bool _started, _deathsLoaded, _heatLoaded;

        private void SaveHistory()
        {
            if (!_started) return; // nothing loaded yet
            SaveDeaths();
            SaveHeat();
        }

        // True: read, or no file yet (data = null). False: unreadable.
        private bool TryRead<T>(string file, bool firstTry, out T data) where T : class
        {
            data = null;
            try
            {
                if (!Interface.Oxide.DataFileSystem.ExistsDatafile(file)) return true;
                data = Interface.Oxide.DataFileSystem.ReadObject<T>(file);
                if (data == null) throw new JsonException("the file is empty");
                if (!firstTry) Puts($"Data file {file}.json can be read again. Its history is restored.");
                return true;
            }
            catch (Exception e)
            {
                data = null;
                if (firstTry)
                    PrintError($"Could not read data file {file}.json ({e.Message}). It will not be overwritten. " +
                               "The plugin tries again at every server save; repair the file, or delete it to start from zero.");
                return false;
            }
        }

        private bool TryWrite<T>(string file, T data)
        {
            try
            {
                Interface.Oxide.DataFileSystem.WriteObject(file, data);
                return true;
            }
            catch (Exception e)
            {
                PrintWarning($"Could not save data file {file}.json: {e.Message}");
                return false;
            }
        }

        #endregion

        #region Helpers

        private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        private static string ToJson(object o) => JsonConvert.SerializeObject(o, Formatting.None);

        // RCON and server console have no connection; F1 calls are ignored.
        private static bool FromConsoleOrRcon(ConsoleSystem.Arg arg) => arg.Connection == null;

        private string NameOf(ulong id)
        {
            var p = covalence.Players.FindPlayerById(id.ToString());
            return p != null && !string.IsNullOrEmpty(p.Name) ? p.Name : id.ToString();
        }

        private static ulong TeamOf(BasePlayer p, Dictionary<ulong, ulong> leaders)
        {
            ulong teamId = p.currentTeam;
            if (teamId == 0) return 0;
            if (leaders.ContainsKey(teamId)) return teamId;
            var team = RelationshipManager.ServerInstance != null ? RelationshipManager.ServerInstance.FindTeam(teamId) : null;
            if (team == null) return 0;
            leaders[teamId] = team.teamLeader;
            return teamId;
        }

        // Minimal JSON writer, faster than dictionaries for big lists.
        private static void Str(StringBuilder sb, string s)
        {
            if (s == null) { sb.Append("null"); return; }
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20 || c == 0x2028 || c == 0x2029) sb.Append("\\u").Append(((int)c).ToString("x4", Inv));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        // Steam IDs don't fit JS numbers: send as strings.
        private static void Id(StringBuilder sb, ulong id)
        {
            if (id == 0) { sb.Append("null"); return; }
            sb.Append('"').Append(id.ToString(Inv)).Append('"');
        }

        private static void Int(StringBuilder sb, long v) => sb.Append(v.ToString(Inv));

        private static void Int(StringBuilder sb, float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) v = 0f;
            sb.Append(((long)Math.Round(v)).ToString(Inv));
        }

        private static void Num(StringBuilder sb, float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) v = 0f;
            sb.Append(Math.Round(v, 1).ToString("0.#", Inv));
        }

        private static void Teams(StringBuilder sb, Dictionary<ulong, ulong> leaders)
        {
            sb.Append("\"teams\":{");
            bool first = true;
            foreach (var kv in leaders)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(kv.Key.ToString(Inv)).Append("\":");
                Id(sb, kv.Value);
            }
            sb.Append('}');
        }

        #endregion

        #region Players and sleepers

        [ConsoleCommand("livemap.players")]
        private void CmdPlayers(ConsoleSystem.Arg arg)
        {
            if (!FromConsoleOrRcon(arg)) return;
            arg.ReplyWith(_playersReply.Fresh(PlayersCacheSeconds) ? _playersReply.Json : _playersReply.Set(BuildPlayersReply()));
        }

        private string BuildPlayersReply()
        {
            CollectOnline(_snaps, _teamLeaders, _seen);
            UpdateSleepersVersion();
            int sleeperCount = _config.SendSleepers ? Math.Max(0, CountSleepers()) : 0;
            CollectEvents(_eventSnaps);
            CollectRaids(_raidList);
            return WritePlayers(_snaps, _teamLeaders, _sleepersVersion, sleeperCount, _nextDeathId - 1, _eventSnaps, _raidList);
        }

        private void CollectOnline(List<PlayerSnap> into, Dictionary<ulong, ulong> leaders, HashSet<ulong> seen)
        {
            into.Clear();
            leaders.Clear();
            seen.Clear();
            foreach (var p in BasePlayer.activePlayerList)
            {
                // Connected but not awake yet: also in the sleepers list.
                if (p == null || p.IsNpc || !ExtensionMethods.IsSteamId(p.userID) || !seen.Add(p.userID)) continue;
                var pos = p.transform.position;

                string mounted = null;
                var mount = p.GetMounted();
                if (mount != null)
                {
                    var vehicle = p.GetMountedVehicle();
                    mounted = vehicle != null ? vehicle.ShortPrefabName : mount.ShortPrefabName;
                }

                bool dead = p.IsDead();
                into.Add(new PlayerSnap
                {
                    Id = p.userID,
                    Name = p.displayName,
                    X = pos.x,
                    Z = pos.z,
                    Heading = dead ? -1f : p.eyes.rotation.eulerAngles.y,
                    Health = p.health,
                    Flags = (p.IsSleeping() ? 1 : 0) | (dead ? 2 : 0),
                    Team = TeamOf(p, leaders),
                    Mounted = mounted,
                    Connected = p.Connection != null ? (int)p.Connection.GetSecondsConnected() : 0
                });
            }
        }

        private int CountSleepers()
        {
            // Skip sleepers that are online.
            int n = 0;
            foreach (var p in BasePlayer.sleepingPlayerList)
                if (p != null && !p.IsNpc && ExtensionMethods.IsSteamId(p.userID) && !_seen.Contains(p.userID)) n++;
            return n;
        }

        private void UpdateSleepersVersion()
        {
            // Changes when someone falls asleep, wakes up or dies.
            int count = 0;
            ulong hash = 0;
            foreach (var p in BasePlayer.sleepingPlayerList)
            {
                if (p == null) continue;
                count++;
                hash ^= p.userID * 0x9E3779B97F4A7C15UL;
            }
            if (count != _sleepersCount || hash != _sleepersHash)
            {
                _sleepersCount = count;
                _sleepersHash = hash;
                _sleepersVersion++;
            }
        }

        private string WritePlayers(List<PlayerSnap> online, Dictionary<ulong, ulong> leaders, int sleepersVersion, int sleeperCount, int lastDeath, List<EventSnap> events, List<Raid> raids)
        {
            float hour = TOD_Sky.Instance != null ? TOD_Sky.Instance.Cycle.Hour : -1f;
            var sb = _sb.Clear();
            sb.Append("{\"type\":\"players\",\"version\":");
            Str(sb, Version.ToString());
            sb.Append(",\"now\":"); Int(sb, Now());
            sb.Append(",\"size\":"); Int(sb, (long)World.Size);
            sb.Append(",\"seed\":"); Int(sb, (long)World.Seed);
            sb.Append(",\"hour\":"); Num(sb, hour);
            sb.Append(",\"sleepersVersion\":"); Int(sb, sleepersVersion);
            sb.Append(",\"sleeperCount\":"); Int(sb, sleeperCount);
            sb.Append(",\"lastDeath\":"); Int(sb, lastDeath);
            sb.Append(',');
            Teams(sb, leaders);
            // Each player: [steamId, name, x, z, heading (-1 = none), health, flags, teamId, vehicle, seconds connected]
            sb.Append(",\"online\":[");
            for (int i = 0; i < online.Count; i++)
            {
                var s = online[i];
                if (i > 0) sb.Append(',');
                sb.Append('['); Id(sb, s.Id);
                sb.Append(','); Str(sb, s.Name);
                sb.Append(','); Num(sb, s.X);
                sb.Append(','); Num(sb, s.Z);
                sb.Append(','); Int(sb, s.Heading);
                sb.Append(','); Int(sb, s.Health);
                sb.Append(','); Int(sb, s.Flags);
                sb.Append(','); Id(sb, s.Team);
                sb.Append(','); Str(sb, s.Mounted);
                sb.Append(','); Int(sb, s.Connected);
                sb.Append(']');
            }
            sb.Append(']');
            WriteEvents(sb, events);
            WriteRaids(sb, raids);
            sb.Append('}');
            return sb.ToString();
        }

        [ConsoleCommand("livemap.sleepers")]
        private void CmdSleepers(ConsoleSystem.Arg arg)
        {
            if (!FromConsoleOrRcon(arg)) return;
            if (!_config.SendSleepers)
            {
                arg.ReplyWith("{\"type\":\"sleepers\",\"disabled\":true,\"version\":0,\"teams\":{},\"sleepers\":[]}");
                return;
            }

            UpdateSleepersVersion();
            bool current = _sleepersReply.Json != null && _sleepersReplyVersion == _sleepersVersion;
            if (!current && !_sleepersReply.Fresh(SleepersMinRebuildSeconds))
            {
                var online = new HashSet<ulong>();
                foreach (var p in BasePlayer.activePlayerList) if (p != null) online.Add(p.userID);
                var leaders = new Dictionary<ulong, ulong>();
                var list = new List<PlayerSnap>(BasePlayer.sleepingPlayerList.Count);
                CollectSleepers(list, leaders, online);
                _sleepersReplyVersion = _sleepersVersion;
                _sleepersReply.Set(WriteSleepers(list, leaders, _sleepersVersion));
            }
            arg.ReplyWith(_sleepersReply.Json);
        }

        private static void CollectSleepers(List<PlayerSnap> into, Dictionary<ulong, ulong> leaders, HashSet<ulong> online)
        {
            foreach (var p in BasePlayer.sleepingPlayerList)
            {
                if (p == null || p.IsNpc || !ExtensionMethods.IsSteamId(p.userID) || online.Contains(p.userID)) continue;
                var pos = p.transform.position;
                into.Add(new PlayerSnap
                {
                    Id = p.userID,
                    Name = p.displayName,
                    X = pos.x,
                    Z = pos.z,
                    Health = p.health,
                    Flags = p.IsDead() ? 2 : 0,
                    Team = TeamOf(p, leaders)
                });
            }
        }

        private string WriteSleepers(List<PlayerSnap> sleepers, Dictionary<ulong, ulong> leaders, int version)
        {
            var sb = _sb.Clear();
            sb.Append("{\"type\":\"sleepers\",\"version\":"); Int(sb, version);
            sb.Append(',');
            Teams(sb, leaders);
            // Each sleeper: [steamId, name, x, z, health, flags, teamId]
            sb.Append(",\"sleepers\":[");
            for (int i = 0; i < sleepers.Count; i++)
            {
                var s = sleepers[i];
                if (i > 0) sb.Append(',');
                sb.Append('['); Id(sb, s.Id);
                sb.Append(','); Str(sb, s.Name);
                sb.Append(','); Int(sb, s.X);
                sb.Append(','); Int(sb, s.Z);
                sb.Append(','); Int(sb, s.Health);
                sb.Append(','); Int(sb, s.Flags);
                sb.Append(','); Id(sb, s.Team);
                sb.Append(']');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        #endregion

        #region Trails

        private void SampleTrails()
        {
            int now = (int)(Now() - _epoch);
            int cutoff = now - _config.TrailMinutes * 60;
            float minMoveSq = _config.TrailMinMove * _config.TrailMinMove;

            foreach (var p in BasePlayer.activePlayerList)
            {
                if (p == null || p.IsNpc || p.IsDead() || !ExtensionMethods.IsSteamId(p.userID)) continue;
                var pos = p.transform.position;
                List<TrailPoint> trail;
                if (!_trails.TryGetValue(p.userID, out trail)) _trails[p.userID] = trail = new List<TrailPoint>();
                bool moved = true;
                if (trail.Count > 0)
                {
                    var last = trail[trail.Count - 1];
                    float dx = pos.x - last.X, dz = pos.z - last.Z;
                    moved = dx * dx + dz * dz >= minMoveSq;
                }
                if (_config.Heatmap && (moved || _config.HeatCountIdle) && !p.IsSleeping()) HeatAdd(HeatActivity, pos.x, pos.z);
                if (moved) trail.Add(new TrailPoint { T = now, X = pos.x, Z = pos.z });
            }

            _emptyTrails.Clear();
            foreach (var kv in _trails)
            {
                var trail = kv.Value;
                int old = 0;
                while (old < trail.Count && trail[old].T < cutoff) old++;
                if (old > 0) trail.RemoveRange(0, old);
                if (trail.Count == 0) _emptyTrails.Add(kv.Key);
            }
            foreach (var id in _emptyTrails) _trails.Remove(id);
        }

        [ConsoleCommand("livemap.trails")]
        private void CmdTrails(ConsoleSystem.Arg arg)
        {
            if (!FromConsoleOrRcon(arg)) return;

            ulong one;
            if (ulong.TryParse(arg.GetString(0), out one))
            {
                // One player's full trail
                List<TrailPoint> trail;
                _trails.TryGetValue(one, out trail);
                var sb = _sb.Clear();
                sb.Append("{\"type\":\"trail\",\"id\":"); Id(sb, one);
                sb.Append(",\"trail\":");
                WriteTrail(sb, trail, 1);
                sb.Append('}');
                arg.ReplyWith(sb.ToString());
                return;
            }

            if (!arg.IsRcon)
            {
                // From the console: summary only
                int points = 0;
                foreach (var trail in _trails.Values) points += trail.Count;
                arg.ReplyWith($"Trails: {_trails.Count} player(s), {points} point(s) from the last {_config.TrailMinutes} minutes.");
                return;
            }

            if (_trailsReply.Fresh(TrailsCacheSeconds)) { arg.ReplyWith(_trailsReply.Json); return; }
            arg.ReplyWith(_trailsReply.Set(WriteTrails(_trails, _config.MaxTrailPoints)));
        }

        private string WriteTrails(Dictionary<ulong, List<TrailPoint>> trails, int maxPoints)
        {
            // Thin out above the limit, always keeping the newest point.
            int total = 0;
            foreach (var t in trails.Values) total += t.Count;
            int step = Math.Max(1, (total + maxPoints - 1) / maxPoints);

            var sb = _sb.Clear();
            sb.Append("{\"type\":\"trails\",\"now\":"); Int(sb, Now());
            sb.Append(",\"minutes\":"); Int(sb, _config.TrailMinutes);
            sb.Append(",\"step\":"); Int(sb, step);
            // Each trail: [time, x, z, time, x, z, ...]
            sb.Append(",\"trails\":{");
            bool first = true;
            foreach (var kv in trails)
            {
                if (kv.Value.Count == 0) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(kv.Key.ToString(Inv)).Append("\":");
                WriteTrail(sb, kv.Value, step);
            }
            sb.Append("}}");
            return sb.ToString();
        }

        private void WriteTrail(StringBuilder sb, List<TrailPoint> trail, int step)
        {
            sb.Append('[');
            if (trail != null && trail.Count > 0)
            {
                int last = trail.Count - 1;
                bool first = true;
                for (int i = 0; i <= last; i = i == last ? last + 1 : Math.Min(i + step, last))
                {
                    var p = trail[i];
                    if (!first) sb.Append(',');
                    first = false;
                    Int(sb, _epoch + p.T);
                    sb.Append(','); Int(sb, p.X);
                    sb.Append(','); Int(sb, p.Z);
                }
            }
            sb.Append(']');
        }

        #endregion

        #region Deaths

        private class DeathRecord
        {
            public int id;
            public long time;       // unix seconds
            public string victim;
            public string victimId;
            public string killer;   // player name, short prefab name, or damage type
            public string killerId; // set only when killed by a real player
            public string weapon;
            public int distance;
            public float x, z;
            public string grid;
        }

        private void LoadDeaths()
        {
            List<DeathRecord> saved;
            _deathsLoaded = TryRead(DeathsFile, !_started, out saved);
            if (saved != null)
            {
                saved.RemoveAll(d => d == null);
                _deaths.InsertRange(0, saved); // before any deaths since the failed read
                foreach (var d in saved) if (d.id >= _nextDeathId) _nextDeathId = d.id + 1;
            }
            else if (!_deathsLoaded && !_started)
            {
                _nextDeathId = (int)(Now() - 1600000000L); // above every id in the unreadable file
            }
            PruneDeaths();
        }

        private void SaveDeaths()
        {
            if (!_deathsLoaded) LoadDeaths();
            if (!_deathsLoaded) return;
            PruneDeaths();
            TryWrite(DeathsFile, _deaths);
        }

        private void PruneDeaths()
        {
            long cutoff = Now() - _config.DeathMinutes * 60L;
            int old = 0;
            while (old < _deaths.Count && (_deaths[old].time < cutoff || _deaths.Count - old > _config.MaxDeaths)) old++;
            if (old > 0) _deaths.RemoveRange(0, old);
        }

        [ConsoleCommand("livemap.deaths")]
        private void CmdDeaths(ConsoleSystem.Arg arg)
        {
            if (!FromConsoleOrRcon(arg)) return;
            int after = arg.GetInt(0, 0);
            PruneDeaths();
            var list = new List<DeathRecord>();
            foreach (var d in _deaths) if (d.id > after) list.Add(d);
            arg.ReplyWith(ToJson(new Dictionary<string, object>
            {
                ["type"] = "deaths",
                ["now"] = Now(),
                ["lastDeath"] = _nextDeathId - 1,
                ["keepMinutes"] = _config.DeathMinutes,
                ["deaths"] = list
            }));
        }

        private void OnPlayerDeath(BasePlayer player, HitInfo info)
        {
            if (player == null || player.IsNpc || !ExtensionMethods.IsSteamId(player.userID)) return;
            try
            {
                var pos = player.transform.position;
                var rec = new DeathRecord
                {
                    id = _nextDeathId++,
                    time = Now(),
                    victim = player.displayName,
                    victimId = player.UserIDString,
                    x = (float)Math.Round(pos.x, 1),
                    z = (float)Math.Round(pos.z, 1),
                    grid = MapHelper.PositionToString(pos)
                };

                BaseEntity initiator = info?.Initiator;
                var killerPlayer = info?.InitiatorPlayer;
                if (killerPlayer != null && killerPlayer == player)
                {
                    rec.killer = "themselves";
                }
                else if (killerPlayer != null && !killerPlayer.IsNpc && ExtensionMethods.IsSteamId(killerPlayer.userID))
                {
                    rec.killer = killerPlayer.displayName;
                    rec.killerId = killerPlayer.UserIDString;
                }
                else if (initiator != null)
                {
                    rec.killer = Pretty(initiator.ShortPrefabName);
                }
                else
                {
                    rec.killer = player.lastDamage.ToString().ToLowerInvariant();
                }

                if (info != null)
                {
                    string weapon = null;
                    var item = info.Weapon != null ? info.Weapon.GetItem() : null;
                    if (item != null) weapon = item.info.displayName.english;
                    else if (info.WeaponPrefab != null) weapon = Pretty(info.WeaponPrefab.ShortPrefabName);
                    rec.weapon = weapon;

                    float dist = info.ProjectileDistance;
                    if (dist <= 0f && initiator != null && initiator != player)
                        dist = Vector3.Distance(initiator.transform.position, pos);
                    rec.distance = Mathf.RoundToInt(dist);
                }

                _deaths.Add(rec);
                PruneDeaths();
                _playersReply.Json = null; // next answer reports the new death
                if (_config.Heatmap)
                {
                    HeatAdd(HeatDeaths, pos.x, pos.z);
                    if (rec.killerId != null) HeatAdd(HeatPvp, pos.x, pos.z);
                }
            }
            catch (Exception e)
            {
                PrintWarning("Could not record a death: " + e.Message);
            }
        }

        private static string Pretty(string shortPrefab)
        {
            if (string.IsNullOrEmpty(shortPrefab)) return "unknown";
            string s = shortPrefab.Replace(".entity", "").Replace(".deployed", "").Replace("_deployed", "");
            return s.Replace('_', ' ').Replace('.', ' ').Trim();
        }

        #endregion

        #region Bases

        [ConsoleCommand("livemap.bases")]
        private void CmdBases(ConsoleSystem.Arg arg)
        {
            if (!FromConsoleOrRcon(arg)) return;
            if (!_config.SendBases)
            {
                arg.ReplyWith("{\"type\":\"bases\",\"disabled\":true,\"complete\":true,\"bases\":[],\"names\":{}}");
                return;
            }

            _lastBasesRequest = Time.realtimeSinceStartup;
            if (_scanTimer == null || _scanTimer.Destroyed)
            {
                _scanTimer = timer.Every(BaseScanTickSeconds, ScanTick);
                if (!_scanRunning) StartScanCycle();
            }

            float maxAge = _scanDoneOnce ? BasesCacheSeconds : BasesCacheWhileScanningSeconds;
            if (_basesReply.Fresh(maxAge)) { arg.ReplyWith(_basesReply.Json); return; }

            var list = new List<BaseSnap>();
            int total, measured;
            CollectBases(list, out total, out measured);
            arg.ReplyWith(_basesReply.Set(WriteBases(list, _scanDoneOnce, measured, total, NameOf)));
        }

        // Building sizes are measured a few at a time.
        // TCs come from BuildingManager: no world scans or spawn hooks.
        private void StartScanCycle()
        {
            _scanQueue.Clear();
            _scanIds.Clear();
            if (BuildingManager.server != null)
            {
                foreach (var b in BuildingManager.server.buildingDictionary.Values)
                {
                    if (b == null || b.buildingPrivileges == null || b.buildingPrivileges.Count == 0) continue;
                    if (_scanIds.Add(b.ID)) _scanQueue.Enqueue(b.ID);
                }
            }

            _scanGone.Clear();
            foreach (var id in _buildings.Keys) if (!_scanIds.Contains(id)) _scanGone.Add(id);
            foreach (var id in _scanGone) _buildings.Remove(id);

            _scanRunning = true;
            _scanCycleStart = Time.realtimeSinceStartup;
        }

        private void ScanTick()
        {
            float now = Time.realtimeSinceStartup;
            if (now - _lastBasesRequest > BaseScanIdleStopSeconds)
            {
                // No page watching: stop until asked again.
                _scanTimer?.Destroy();
                _scanTimer = null;
                return;
            }

            if (_scanQueue.Count == 0)
            {
                if (_scanRunning)
                {
                    _scanRunning = false;
                    _scanDoneOnce = true;
                    _basesReply.Json = null; // send finished outlines next time
                }
                if (now - _scanCycleStart >= BaseScanMinCycleSeconds) StartScanCycle();
                return;
            }

            if (BuildingManager.server == null) return;
            var sw = Stopwatch.StartNew();
            while (_scanQueue.Count > 0 && sw.Elapsed.TotalMilliseconds < _config.ScanBudgetMs)
            {
                uint id = _scanQueue.Dequeue();
                var building = BuildingManager.server.GetBuilding(id);
                if (building == null || building.buildingPrivileges == null || building.buildingPrivileges.Count == 0)
                {
                    _buildings.Remove(id);
                    continue;
                }
                _buildings[id] = Measure(building);
            }
        }

        private static BuildingInfo Measure(BuildingManager.Building building)
        {
            var info = new BuildingInfo { MinX = float.MaxValue, MaxX = float.MinValue, MinZ = float.MaxValue, MaxZ = float.MinValue };
            foreach (var b in building.buildingBlocks)
            {
                if (b == null) continue;
                var bp = b.transform.position;
                if (bp.x < info.MinX) info.MinX = bp.x;
                if (bp.x > info.MaxX) info.MaxX = bp.x;
                if (bp.z < info.MinZ) info.MinZ = bp.z;
                if (bp.z > info.MaxZ) info.MaxZ = bp.z;
                info.Blocks++;
            }
            return info;
        }

        private void CollectBases(List<BaseSnap> into, out int total, out int measured)
        {
            total = measured = 0;
            if (BuildingManager.server == null) return;
            var leaders = new Dictionary<ulong, ulong>();
            foreach (var building in BuildingManager.server.buildingDictionary.Values)
            {
                if (building == null || building.buildingPrivileges == null || building.buildingPrivileges.Count == 0) continue;
                total++;
                BuildingInfo info;
                if (_buildings.TryGetValue(building.ID, out info)) measured++;

                bool extra = false;
                foreach (var tc in building.buildingPrivileges)
                {
                    if (tc == null || tc.IsDestroyed) continue;
                    var pos = tc.transform.position;
                    var snap = new BaseSnap
                    {
                        TcId = tc.net != null ? tc.net.ID.Value : 0,
                        X = pos.x,
                        Z = pos.z,
                        Owner = tc.OwnerID,
                        Extra = extra,
                        Auth = tc.authorizedPlayers,
                        Blocks = -1,
                        MinX = pos.x, MaxX = pos.x, MinZ = pos.z, MaxZ = pos.z
                    };
                    if (info != null && info.Blocks > 0)
                    {
                        snap.Blocks = info.Blocks;
                        snap.MinX = Math.Min(info.MinX, pos.x);
                        snap.MaxX = Math.Max(info.MaxX, pos.x);
                        snap.MinZ = Math.Min(info.MinZ, pos.z);
                        snap.MaxZ = Math.Max(info.MaxZ, pos.z);
                    }
                    else if (info != null) snap.Blocks = 0;

                    if (tc.OwnerID != 0 && RelationshipManager.ServerInstance != null)
                    {
                        var t = RelationshipManager.ServerInstance.FindPlayersTeam(tc.OwnerID);
                        if (t != null) snap.Team = t.teamID;
                    }
                    into.Add(snap);
                    extra = true;
                }
            }
        }

        private string WriteBases(List<BaseSnap> bases, bool complete, int measured, int total, Func<ulong, string> nameOf)
        {
            var names = new Dictionary<ulong, string>();
            var sb = _sb.Clear();
            sb.Append("{\"type\":\"bases\",\"complete\":").Append(complete ? "true" : "false");
            sb.Append(",\"measured\":"); Int(sb, measured);
            sb.Append(",\"total\":"); Int(sb, total);
            // Each base: [cupboardId, x, z, ownerId, teamId, blocks (-1 = not measured yet), extraCupboard (0/1),
            //             minX, maxX, minZ, maxZ, [authorised steamIds]]   (outline padded by 3 m)
            sb.Append(",\"bases\":[");
            for (int i = 0; i < bases.Count; i++)
            {
                var b = bases[i];
                if (i > 0) sb.Append(',');
                sb.Append('['); sb.Append('"').Append(b.TcId.ToString(Inv)).Append('"');
                sb.Append(','); Int(sb, b.X);
                sb.Append(','); Int(sb, b.Z);
                sb.Append(','); Id(sb, b.Owner);
                sb.Append(','); Id(sb, b.Team);
                sb.Append(','); Int(sb, b.Blocks);
                sb.Append(',').Append(b.Extra ? '1' : '0');
                sb.Append(','); Int(sb, b.MinX - 3f);
                sb.Append(','); Int(sb, b.MaxX + 3f);
                sb.Append(','); Int(sb, b.MinZ - 3f);
                sb.Append(','); Int(sb, b.MaxZ + 3f);
                sb.Append(",[");
                bool first = true;
                if (b.Auth != null)
                {
                    foreach (var id in b.Auth)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        Id(sb, id);
                        if (!names.ContainsKey(id)) names[id] = nameOf(id);
                    }
                }
                sb.Append("]]");
                if (b.Owner != 0 && !names.ContainsKey(b.Owner)) names[b.Owner] = nameOf(b.Owner);
            }
            sb.Append("],\"names\":{");
            bool firstName = true;
            foreach (var kv in names)
            {
                if (!firstName) sb.Append(',');
                firstName = false;
                sb.Append('"').Append(kv.Key.ToString(Inv)).Append("\":");
                Str(sb, kv.Value);
            }
            sb.Append("}}");
            return sb.ToString();
        }

        #endregion

        #region Game events

        // Event entities are tracked from spawn (plus one scan on load); Deep Sea comes from the game's lists.

        private const float EventNewsMinutes = 30f;
        private readonly HashSet<BaseEntity> _eventEnts = new HashSet<BaseEntity>();
        private readonly List<BaseEntity> _eventGone = new List<BaseEntity>();
        private readonly List<EventSnap> _eventSnaps = new List<EventSnap>();
        private readonly List<EventNews> _news = new List<EventNews>();
        private int _nextNewsId = 1;

        private struct EventSnap
        {
            public ulong Id;
            public string Kind;
            public float X, Z, Heading;
            public int Value; // health % (helicopter, Bradley), seconds left (crate being hacked; 0 = open), or -1
        }

        private class EventNews
        {
            public int Id;
            public long Time;
            public string Kind, What, By; // e.g. "heli", "destroyed", player name
            public float X, Z;
            public string Grid;
        }

        private static string EventKind(BaseEntity e)
        {
            if (e is PatrolHelicopter) return "heli";
            if (e is CH47HelicopterAIController) return "ch47";
            if (e is CargoShip) return "cargo";
            if (e is BradleyAPC) return "bradley";
            if (e is CargoPlane) return "plane";
            if (e is SupplyDrop) return "drop";
            if (e is HackableLockedCrate) return "crate";
            if (e is TravellingVendor) return "vendor";
            return null;
        }

        private void FindEvents()
        {
            foreach (var n in BaseNetworkable.serverEntities)
            {
                var e = n as BaseEntity;
                if (e != null && EventKind(e) != null) _eventEnts.Add(e);
            }
        }

        private void TrackEvent(BaseEntity e)
        {
            if (e != null) _eventEnts.Add(e);
        }

        private void OnEntitySpawned(PatrolHelicopter e) => TrackEvent(e);
        private void OnEntitySpawned(CH47HelicopterAIController e) => TrackEvent(e);
        private void OnEntitySpawned(CargoShip e) => TrackEvent(e);
        private void OnEntitySpawned(BradleyAPC e) => TrackEvent(e);
        private void OnEntitySpawned(CargoPlane e) => TrackEvent(e);
        private void OnEntitySpawned(SupplyDrop e) => TrackEvent(e);
        private void OnEntitySpawned(HackableLockedCrate e) => TrackEvent(e);
        private void OnEntitySpawned(TravellingVendor e) => TrackEvent(e);

        private void OnEntityDeath(PatrolHelicopter e, HitInfo info) => AddNews(e, "heli", "destroyed", info);
        private void OnEntityDeath(BradleyAPC e, HitInfo info) => AddNews(e, "bradley", "destroyed", info);

        private void AddNews(BaseEntity e, string kind, string what, HitInfo info)
        {
            if (e == null) return;
            var pos = e.transform.position;
            var by = info?.InitiatorPlayer;
            _news.Add(new EventNews
            {
                Id = _nextNewsId++, Time = Now(), Kind = kind, What = what,
                By = by != null && !by.IsNpc && ExtensionMethods.IsSteamId(by.userID) ? by.displayName : null,
                X = pos.x, Z = pos.z, Grid = MapHelper.PositionToString(pos)
            });
            _playersReply.Json = null;
        }

        private void CollectEvents(List<EventSnap> into)
        {
            into.Clear();
            _eventGone.Clear();
            foreach (var e in _eventEnts)
            {
                if (e == null || e.IsDestroyed) { _eventGone.Add(e); continue; }
                string kind = EventKind(e);
                int value = -1;
                var combat = e as BaseCombatEntity;
                if ((kind == "heli" || kind == "bradley") && combat != null && combat.MaxHealth() > 0f)
                    value = Mathf.Clamp(Mathf.RoundToInt(combat.health / combat.MaxHealth() * 100f), 0, 100);
                var crate = e as HackableLockedCrate;
                if (crate != null)
                {
                    if (crate.IsFullyHacked()) value = 0;
                    else if (crate.IsBeingHacked()) value = Mathf.Max(1, Mathf.CeilToInt(HackableLockedCrate.requiredHackSeconds - crate.hackSeconds));
                }
                AddSnap(into, e, kind, value);
            }
            foreach (var e in _eventGone) _eventEnts.Remove(e);

            AddDeepSea(into, DeepSeaManager.ServerGhostShips, "ghostship");
            AddDeepSea(into, DeepSeaManager.ServerIslands, "island");
            AddDeepSea(into, DeepSeaManager.ServerFloatingCities, "city");

            long cutoff = Now() - (long)(EventNewsMinutes * 60);
            int old = 0;
            while (old < _news.Count && _news[old].Time < cutoff) old++;
            if (old > 0) _news.RemoveRange(0, old);
        }

        private static void AddSnap(List<EventSnap> into, BaseEntity e, string kind, int value)
        {
            var pos = e.transform.position;
            into.Add(new EventSnap
            {
                Id = e.net != null ? e.net.ID.Value : 0,
                Kind = kind, X = pos.x, Z = pos.z,
                Heading = e.transform.eulerAngles.y,
                Value = value
            });
        }

        private static void AddDeepSea<T>(List<EventSnap> into, IEnumerable<T> list, string kind) where T : BaseEntity
        {
            if (list == null) return;
            foreach (var e in list)
                if (e != null && !e.IsDestroyed) AddSnap(into, e, kind, -1);
        }

        private void WriteEvents(StringBuilder sb, List<EventSnap> events)
        {
            // Each event: [entityId, kind, x, z, heading, value]
            sb.Append(",\"events\":[");
            for (int i = 0; i < events.Count; i++)
            {
                var s = events[i];
                if (i > 0) sb.Append(',');
                sb.Append("[\"").Append(s.Id.ToString(Inv)).Append("\",");
                Str(sb, s.Kind);
                sb.Append(','); Int(sb, s.X);
                sb.Append(','); Int(sb, s.Z);
                sb.Append(','); Int(sb, s.Heading);
                sb.Append(','); Int(sb, s.Value);
                sb.Append(']');
            }
            // Recent news: [id, time, kind, what, byPlayer, x, z, grid]
            sb.Append("],\"news\":[");
            for (int i = 0; i < _news.Count; i++)
            {
                var n = _news[i];
                if (i > 0) sb.Append(',');
                sb.Append('['); Int(sb, n.Id);
                sb.Append(','); Int(sb, n.Time);
                sb.Append(','); Str(sb, n.Kind);
                sb.Append(','); Str(sb, n.What);
                sb.Append(','); Str(sb, n.By);
                sb.Append(','); Int(sb, n.X);
                sb.Append(','); Int(sb, n.Z);
                sb.Append(','); Str(sb, n.Grid);
                sb.Append(']');
            }
            sb.Append(']');
        }

        #endregion

        #region Raids

        // Raids are only checked on explosive throws, rocket launches and explosive building-part deaths;
        // no OnEntityTakeDamage (far too frequent on big servers). Grouped per cupboard, player-owned only.

        private const int RaidMaxAttackers = 5;
        private const float RocketAimDistance = 200f;
        private static readonly HashSet<string> RaidThrown = new HashSet<string>
            { "explosive.timed.deployed", "explosive.satchel.deployed", "grenade.beancan.deployed" };
        private static readonly HashSet<string> RaidRockets = new HashSet<string> { "rocket_basic", "rocket_fire" };

        private readonly Dictionary<ulong, Raid> _raids = new Dictionary<ulong, Raid>(); // key: cupboard id
        private readonly List<Raid> _raidList = new List<Raid>();
        private readonly List<ulong> _raidGone = new List<ulong>();
        private int _nextRaidId = 1;

        private class Raid
        {
            public int Id;
            public ulong TcId, Owner;
            public string OwnerName;
            public float X, Z;
            public long Started, Last;
            public int Explosives, Destroyed;
            public readonly List<ulong> AttackerIds = new List<ulong>();
            public readonly List<string> AttackerNames = new List<string>();
        }

        private void OnExplosiveThrown(BasePlayer player, BaseEntity entity, ThrownWeapon item) => OnRaidThrow(player, entity);
        private void OnExplosiveDropped(BasePlayer player, BaseEntity entity, ThrownWeapon item) => OnRaidThrow(player, entity);

        private void OnRaidThrow(BasePlayer player, BaseEntity entity)
        {
            if (!_config.RaidAlerts || player == null || entity == null || !RaidThrown.Contains(entity.ShortPrefabName)) return;
            var near = player.GetBuildingPrivilege(); // fallback: the thrower's base
            // After 1 s the explosive has landed or stuck: use its base.
            timer.Once(1f, () =>
            {
                var tc = entity != null && !entity.IsDestroyed ? entity.GetBuildingPrivilege() : null;
                NoteRaid(tc ?? near, player, 1, 0);
            });
        }

        private void OnRocketLaunched(BasePlayer player, BaseEntity entity)
        {
            if (!_config.RaidAlerts || player == null || entity == null || !RaidRockets.Contains(entity.ShortPrefabName)) return;
            // first building part or deployable along the aim
            RaycastHit hit;
            if (Physics.Raycast(player.eyes.HeadRay(), out hit, RocketAimDistance, Rust.Layers.Mask.Construction | Rust.Layers.Mask.Deployed, QueryTriggerInteraction.Ignore))
            {
                var target = hit.GetEntity();
                if (target != null) NoteRaid(target.GetBuildingPrivilege(), player, 1, 0);
            }
        }

        private void OnEntityDeath(BuildingBlock e, HitInfo info) => OnRaidDestroyed(e, info);
        private void OnEntityDeath(Door e, HitInfo info) => OnRaidDestroyed(e, info);
        private void OnEntityDeath(SimpleBuildingBlock e, HitInfo info) => OnRaidDestroyed(e, info);

        private void OnRaidDestroyed(BaseCombatEntity e, HitInfo info)
        {
            // explosions only
            if (!_config.RaidAlerts || e == null || info == null || info.damageTypes == null ||
                info.damageTypes.Get(Rust.DamageType.Explosion) <= 0f) return;
            var by = info.InitiatorPlayer;
            if (by == null) return;
            var building = (e as DecayEntity)?.GetBuilding();
            var tc = building != null ? building.GetDominatingBuildingPrivilege() : null;
            NoteRaid(tc ?? e.GetBuildingPrivilege(), by, 0, 1);
        }

        private void NoteRaid(BuildingPrivlidge tc, BasePlayer by, int explosives, int destroyed)
        {
            if (tc == null || tc.IsDestroyed || tc.net == null || by == null || by.IsNpc || !ExtensionMethods.IsSteamId(by.userID)) return;
            ulong owner = tc.OwnerID;
            if (!ExtensionMethods.IsSteamId(owner)) return;                // event bases, unowned cupboards
            if (by.userID == owner || tc.IsAuthed(by)) return; // own base
            if (by.currentTeam != 0)
            {
                var team = RelationshipManager.ServerInstance != null ? RelationshipManager.ServerInstance.FindPlayersTeam(owner) : null;
                if (team != null && team.teamID == by.currentTeam) return;
            }

            ulong key = tc.net.ID.Value;
            long now = Now();
            Raid r;
            if (!_raids.TryGetValue(key, out r) || now - r.Last > _config.RaidQuietMinutes * 60f)
            {
                var pos = tc.transform.position;
                r = new Raid { Id = _nextRaidId++, TcId = key, Owner = owner, OwnerName = NameOf(owner), X = pos.x, Z = pos.z, Started = now };
                _raids[key] = r;
            }
            r.Last = now;
            r.Explosives += explosives;
            r.Destroyed += destroyed;
            if (!r.AttackerIds.Contains(by.userID) && r.AttackerIds.Count < RaidMaxAttackers)
            {
                r.AttackerIds.Add(by.userID);
                r.AttackerNames.Add(by.displayName);
            }
            _playersReply.Json = null; // include it in the next answer
        }

        private void CollectRaids(List<Raid> into)
        {
            into.Clear();
            _raidGone.Clear();
            long cutoff = Now() - (long)(_config.RaidQuietMinutes * 60f);
            foreach (var kv in _raids)
            {
                if (kv.Value.Last < cutoff) _raidGone.Add(kv.Key);
                else into.Add(kv.Value);
            }
            foreach (var k in _raidGone) _raids.Remove(k);
        }

        private void WriteRaids(StringBuilder sb, List<Raid> raids)
        {
            // Each raid: [id, x, z, ownerId, ownerName, started, last, explosives, destroyed, [[attackerId, name], ...]]
            sb.Append(",\"raids\":[");
            for (int i = 0; i < raids.Count; i++)
            {
                var r = raids[i];
                if (i > 0) sb.Append(',');
                sb.Append('['); Int(sb, r.Id);
                sb.Append(','); Int(sb, r.X);
                sb.Append(','); Int(sb, r.Z);
                sb.Append(','); Id(sb, r.Owner);
                sb.Append(','); Str(sb, r.OwnerName);
                sb.Append(','); Int(sb, r.Started);
                sb.Append(','); Int(sb, r.Last);
                sb.Append(','); Int(sb, r.Explosives);
                sb.Append(','); Int(sb, r.Destroyed);
                sb.Append(",[");
                for (int k = 0; k < r.AttackerIds.Count; k++)
                {
                    if (k > 0) sb.Append(',');
                    sb.Append('['); Id(sb, r.AttackerIds[k]);
                    sb.Append(','); Str(sb, r.AttackerNames[k]);
                    sb.Append(']');
                }
                sb.Append("]]");
            }
            sb.Append(']');
        }

        #endregion

        #region Heatmap

        // Per-square counts of activity, deaths and PvP kills: 10-minute slots for the last hour (memory only),
        // hourly slots for 24 h and a wipe total (both saved). Sparse: empty squares aren't stored.

        private const string HeatFile = "AdminLiveMap/heatmap";
        private const string HeatActivity = "activity", HeatDeaths = "deaths", HeatPvp = "pvp";
        private const float HeatCacheSeconds = 60f;
        private HeatData _heat;
        private bool _heatDirty, _heatWiped;
        private readonly Dictionary<string, CachedReply> _heatReplies = new Dictionary<string, CachedReply>();

        private class HeatLayer
        {
            public Dictionary<int, int> Total = new Dictionary<int, int>();
            public Dictionary<int, int>[] Hours = new Dictionary<int, int>[24]; // slot = hour number % 24
            public long[] HourOf = new long[24];
            [JsonIgnore] public Dictionary<int, int>[] Tens = new Dictionary<int, int>[6]; // last hour, 10-minute slots
            [JsonIgnore] public long[] TenOf = new long[6];
        }

        private class HeatData
        {
            public string Key = "";
            public Dictionary<string, HeatLayer> Layers = new Dictionary<string, HeatLayer>();
        }

        private string HeatKey() => $"{(int)World.Size}_{World.Seed}_{_config.HeatCells}";

        private void LoadHeat()
        {
            var recent = _heat; // counted since a failed read
            HeatData saved = null;
            _heatLoaded = _heatWiped || TryRead(HeatFile, !_started, out saved);
            if (saved == null || saved.Key != HeatKey() || saved.Layers == null)
            {
                if (_heat == null) _heat = new HeatData { Key = HeatKey() };
                return;
            }
            foreach (var name in new List<string>(saved.Layers.Keys))
            {
                var layer = saved.Layers[name] ?? (saved.Layers[name] = new HeatLayer());
                if (layer.Total == null) layer.Total = new Dictionary<int, int>();
                if (layer.Hours == null || layer.Hours.Length != 24) layer.Hours = new Dictionary<int, int>[24];
                if (layer.HourOf == null || layer.HourOf.Length != 24) layer.HourOf = new long[24];
            }
            _heat = saved;
            if (recent != null)
                foreach (var kv in recent.Layers) MergeLayer(Layer(kv.Key), kv.Value);
        }

        private static void MergeLayer(HeatLayer to, HeatLayer from)
        {
            AddCounts(to.Total, from.Total);
            for (int h = 0; h < 24; h++)
            {
                if (from.Hours[h] == null || from.HourOf[h] < to.HourOf[h]) continue;
                if (to.Hours[h] != null && to.HourOf[h] == from.HourOf[h]) AddCounts(to.Hours[h], from.Hours[h]);
                else to.Hours[h] = from.Hours[h];
                to.HourOf[h] = from.HourOf[h];
            }
            to.Tens = from.Tens; // never saved, so only the recent data has them
            to.TenOf = from.TenOf;
        }

        private static void AddCounts(Dictionary<int, int> to, Dictionary<int, int> from)
        {
            foreach (var kv in from)
            {
                int v;
                to.TryGetValue(kv.Key, out v);
                to[kv.Key] = v + kv.Value;
            }
        }

        private void SaveHeat()
        {
            if (!_heatLoaded) LoadHeat();
            if (!_heatLoaded || _heat == null || !_heatDirty) return;
            if (TryWrite(HeatFile, _heat)) _heatDirty = false;
        }

        private HeatLayer Layer(string name)
        {
            if (_heat == null) _heat = new HeatData { Key = HeatKey() };
            HeatLayer layer;
            if (!_heat.Layers.TryGetValue(name, out layer)) _heat.Layers[name] = layer = new HeatLayer();
            return layer;
        }

        private int HeatIndex(float x, float z)
        {
            float size = World.Size, half = size / 2f;
            int n = _config.HeatCells;
            int cx = (int)((x + half) / size * n), cz = (int)((half - z) / size * n);
            if (x < -half || z > half || cx >= n || cz >= n) return -1; // outside the map
            return cz * n + cx;
        }

        private static void Inc(Dictionary<int, int> d, int idx)
        {
            int v;
            d.TryGetValue(idx, out v);
            d[idx] = v + 1;
        }

        private void HeatAdd(string name, float x, float z)
        {
            int idx = HeatIndex(x, z);
            if (idx < 0) return;
            var layer = Layer(name);
            long now = Now(), hour = now / 3600, ten = now / 600;

            Inc(layer.Total, idx);

            int h = (int)(hour % 24);
            if (layer.Hours[h] == null || layer.HourOf[h] != hour)
            {
                if (layer.Hours[h] == null) layer.Hours[h] = new Dictionary<int, int>(); else layer.Hours[h].Clear();
                layer.HourOf[h] = hour;
            }
            Inc(layer.Hours[h], idx);

            int t = (int)(ten % 6);
            if (layer.Tens[t] == null || layer.TenOf[t] != ten)
            {
                if (layer.Tens[t] == null) layer.Tens[t] = new Dictionary<int, int>(); else layer.Tens[t].Clear();
                layer.TenOf[t] = ten;
            }
            Inc(layer.Tens[t], idx);
            _heatDirty = true;
        }

        private Dictionary<int, int> HeatQuery(string name, string period)
        {
            var layer = Layer(name);
            if (period == "wipe") return layer.Total;
            var sum = new Dictionary<int, int>();
            long now = Now();
            Dictionary<int, int>[] slots = period == "hour" ? layer.Tens : layer.Hours;
            long[] of = period == "hour" ? layer.TenOf : layer.HourOf;
            long current = period == "hour" ? now / 600 : now / 3600;
            int count = slots.Length;
            for (int i = 0; i < count; i++)
            {
                if (slots[i] == null || of[i] <= current - count) continue; // older than the period
                foreach (var kv in slots[i])
                {
                    int v;
                    sum.TryGetValue(kv.Key, out v);
                    sum[kv.Key] = v + kv.Value;
                }
            }
            return sum;
        }

        [ConsoleCommand("livemap.heat")]
        private void CmdHeat(ConsoleSystem.Arg arg)
        {
            if (!FromConsoleOrRcon(arg)) return;
            string name = arg.GetString(0, HeatActivity).ToLowerInvariant();
            string period = arg.GetString(1, "day").ToLowerInvariant();
            if (name != HeatActivity && name != HeatDeaths && name != HeatPvp) name = HeatActivity;
            if (period != "hour" && period != "day" && period != "wipe") period = "day";

            if (!_config.Heatmap)
            {
                arg.ReplyWith("{\"type\":\"heat\",\"disabled\":true,\"layer\":\"" + name + "\",\"period\":\"" + period + "\",\"data\":[]}");
                return;
            }

            if (!arg.IsRcon)
            {
                // From the console: summary only
                var cells = HeatQuery(name, period);
                long total = 0;
                foreach (var v in cells.Values) total += v;
                arg.ReplyWith($"Heatmap {name}, {period}: {total} count(s) in {cells.Count} square(s).");
                return;
            }

            string key = name + "_" + period;
            CachedReply cached;
            if (!_heatReplies.TryGetValue(key, out cached)) _heatReplies[key] = cached = new CachedReply();
            if (!cached.Fresh(HeatCacheSeconds)) cached.Set(WriteHeat(name, period, HeatQuery(name, period)));
            arg.ReplyWith(cached.Json);
        }

        private string WriteHeat(string name, string period, Dictionary<int, int> cells)
        {
            int max = 0;
            long total = 0;
            foreach (var v in cells.Values) { total += v; if (v > max) max = v; }
            var sb = _sb.Clear();
            sb.Append("{\"type\":\"heat\",\"layer\":"); Str(sb, name);
            sb.Append(",\"period\":"); Str(sb, period);
            sb.Append(",\"cells\":"); Int(sb, _config.HeatCells);
            sb.Append(",\"size\":"); Int(sb, (long)World.Size);
            sb.Append(",\"interval\":"); Num(sb, _config.TrailInterval);
            sb.Append(",\"countsIdle\":").Append(_config.HeatCountIdle ? "true" : "false");
            sb.Append(",\"max\":"); Int(sb, max);
            sb.Append(",\"total\":"); Int(sb, total);
            // [index, count, ...]; index = row * cells + column, row 0 = north
            sb.Append(",\"data\":[");
            bool first = true;
            foreach (var kv in cells)
            {
                if (!first) sb.Append(',');
                first = false;
                Int(sb, kv.Key); sb.Append(','); Int(sb, kv.Value);
            }
            sb.Append("]}");
            return sb.ToString();
        }

        #endregion

        #region Map image

        private class MapCache
        {
            public string Key;   // map size, seed and image settings
            public string Image; // data URL
        }

        // For admins: text only, never the 1 MB image.
        [ConsoleCommand("livemap.map")]
        private void CmdMap(ConsoleSystem.Arg arg)
        {
            if (!FromConsoleOrRcon(arg)) return;

            if (arg.GetString(0) != "rerender")
            {
                arg.ReplyWith(_mapReply != null
                    ? "The map image is ready. Type \"livemap.map rerender\" to draw it again."
                    : "The map image is not loaded yet. The Live Map page loads it when it connects. Type \"livemap.map rerender\" to draw it now.");
                return;
            }

            float wait = _lastRender + RerenderCooldownSeconds - Time.realtimeSinceStartup;
            if (wait > 0f)
            {
                arg.ReplyWith($"The map was drawn recently. You can draw it again in {Mathf.CeilToInt(wait)} seconds.");
                return;
            }

            _mapReply = BuildMapReply(true);
            arg.ReplyWith(_mapReply.StartsWith("{\"type\":\"error\"")
                ? "The server could not draw the map image."
                : "Done. Reload the Live Map page to see the new map image.");
        }

        // For the page: map image and monuments as JSON.
        [ConsoleCommand("livemap.mapdata")]
        private void CmdMapData(ConsoleSystem.Arg arg)
        {
            if (!FromConsoleOrRcon(arg)) return;
            if (_mapReply == null) _mapReply = BuildMapReply(false);
            arg.ReplyWith(_mapReply);
        }

        private string BuildMapReply(bool forceRender)
        {
            string key = $"{(int)World.Size}_{World.Seed}_{_config.MapScale}_{_config.OceanMargin}";

            MapCache cache = null;
            if (!forceRender)
            {
                try { cache = Interface.Oxide.DataFileSystem.ReadObject<MapCache>(MapFile); }
                catch { cache = null; }
            }

            if (cache == null || cache.Key != key || string.IsNullOrEmpty(cache.Image))
            {
                Puts("Rendering the map image. This happens once per map; the server may pause for a few seconds.");
                int width, height;
                Color background;
                byte[] bytes = MapImageRenderer.Render(out width, out height, out background, _config.MapScale, true, false, _config.OceanMargin);
                _lastRender = Time.realtimeSinceStartup;
                if (bytes == null) return "{\"type\":\"error\",\"message\":\"The server could not render the map image.\"}";

                bool isPng = bytes.Length > 4 && bytes[0] == 0x89 && bytes[1] == 0x50;
                cache = new MapCache
                {
                    Key = key,
                    Image = (isPng ? "data:image/png;base64," : "data:image/jpeg;base64,") + Convert.ToBase64String(bytes)
                };
                Interface.Oxide.DataFileSystem.WriteObject(MapFile, cache); // overwrites the previous map's image
                Puts($"Map image ready: {width}x{height} pixels, {bytes.Length / 1024} KB");
            }

            var monuments = new List<object>();
            if (TerrainMeta.Path != null && TerrainMeta.Path.Monuments != null)
            {
                foreach (var m in TerrainMeta.Path.Monuments)
                {
                    if (m == null || !m.shouldDisplayOnMap || m.displayPhrase == null) continue;
                    string label = m.displayPhrase.english;
                    if (string.IsNullOrEmpty(label)) continue;
                    var pos = m.transform.position;
                    monuments.Add(new Dictionary<string, object>
                    {
                        ["name"] = label.Trim(),
                        ["x"] = Math.Round(pos.x),
                        ["z"] = Math.Round(pos.z)
                    });
                }
            }

            return ToJson(new Dictionary<string, object>
            {
                ["type"] = "map",
                ["size"] = (int)World.Size,
                ["seed"] = (int)World.Seed,
                ["margin"] = _config.OceanMargin,
                ["cell"] = GridCell,
                ["monuments"] = monuments,
                ["image"] = cache.Image
            });
        }

        #endregion
    }
}
