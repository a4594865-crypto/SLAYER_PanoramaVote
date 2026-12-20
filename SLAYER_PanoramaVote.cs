using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Utils;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Timers;
using PanoramaVote;
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Collections.Frozen;

namespace SLAYER_PanoramaVote;

#pragma warning disable CS8618

public class PanoramaVoteConfig : BasePluginConfig
{
    [JsonPropertyName("VoteDurationSeconds")]
    public float VoteDurationSeconds { get; set; } = 60.0f;
    [JsonPropertyName("VoteCooldownSeconds")]
    public float VoteCooldownSeconds { get; set; } = 90.0f;
    [JsonPropertyName("MinPlayersRequired")]
    public int MinPlayersRequired { get; set; } = 6;
    [JsonPropertyName("RequiredVotePercentage")]
    public float RequiredVotePercentage { get; set; } = 0.8f;
    [JsonPropertyName("JoinMessageDelaySeconds")]
    public float JoinMessageDelaySeconds { get; set; } = 4.0f;
    [JsonPropertyName("JoinMessages")]
    public List<string> JoinMessages { get; set; } = [
        "{Prefix} {White}DEMO下載以及相關指令請至網站 {Lime}c2t.clouds.tw",
        "{Prefix} {Orange}隨 機 隊 伍 {White}以及 {Orange}投 票 換 圖 {White}請參考網站相關指令",
        "{Prefix} {Lime}建 議 反 饋 {White}與 {Lime}異 常 問 題 {White}請至網站填寫問題回報"
    ];
}

public partial class SLAYER_PanoramaVote : BasePlugin, IPluginConfig<PanoramaVoteConfig>
{
    public override string ModuleName => "SLAYER_PanoramaVote";
    public override string ModuleVersion => "3.2_StrictDot_ZeroGC_Secure";
    public override string ModuleAuthor => "SLAYER / Optimized / UltimateVote";
    public override string ModuleDescription => "Panorama RTV, Shuffle Vote with True Zero Allocation (Strict Dot Only)";

    public PanoramaVoteConfig Config { get; set; }
    public CPanoramaVote voteHandler;

    private readonly string Prefix = $" [{ChatColors.Green}系統訊息{ChatColors.White}]";

    private enum VoteType { None, MapChange, Shuffle, Unshuffle }
    private VoteType _currentVoteType = VoteType.None;
    private string _targetMap = string.Empty;

    private double _lastMapVoteTime = -9999.0;
    private double _lastShuffleVoteTime = -9999.0;

    private bool _isMapChanging = false;
    private bool _isShuffleEnabled = false;
    private CounterStrikeSharp.API.Modules.Timers.Timer? _mapChangeTimer = null;

    // 修正：依玩家 Slot 暫存 .rtv 參數，避免將未過濾的玩家聊天字串拼入 Server.ExecuteCommand（徹底防堵指令注入）
    private readonly string[] _pendingRtvArgs = new string[65];

    private static readonly FrozenSet<string> _allowedMaps = new[] {
        "de_mirage", "de_inferno", "de_dust2", "de_nuke", "de_anubis", "de_ancient", "de_cache"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // 修正：改快取 CCSGameRulesProxy 並驗證 IsValid，避免熱重載或實體重建存取失效指標
    private CCSGameRulesProxy? _cachedGameRulesProxy = null;

    public void OnConfigParsed(PanoramaVoteConfig config)
    {
        Config = config;
    }

    public override void Load(bool hotReload)
    {
        voteHandler = new CPanoramaVote(this);
        _isMapChanging = false;
        _isShuffleEnabled = false;
        _currentVoteType = VoteType.None;
        _mapChangeTimer = null;
        Array.Clear(_pendingRtvArgs);

        AddCommandListener("say", OnPlayerSay);
        AddCommandListener("say_team", OnPlayerSay);

        RegisterListener<Listeners.OnClientPutInServer>(playerSlot =>
        {
            var initialPlayer = Utilities.GetPlayerFromSlot(playerSlot);
            if (initialPlayer is not { IsValid: true, IsBot: false, IsHLTV: false }) return;

            AddTimer(Config.JoinMessageDelaySeconds, () =>
            {
                var p = Utilities.GetPlayerFromSlot(playerSlot);
                if (p is { IsValid: true, IsBot: false, IsHLTV: false })
                {
                    foreach (var msg in Config.JoinMessages)
                    {
                        p.PrintToChat(ReplaceColorTags(msg));
                    }
                }
            }, TimerFlags.STOP_ON_MAPCHANGE);
        });

        RegisterListener<Listeners.OnClientDisconnect>(playerSlot =>
        {
            if (playerSlot >= 0 && playerSlot < _pendingRtvArgs.Length)
            {
                _pendingRtvArgs[playerSlot] = string.Empty;
            }

            if (_currentVoteType != VoteType.None && voteHandler.IsVoteInProgress())
            {
                voteHandler.RemovePlayerFromVote(playerSlot);
            }
        });

        RegisterEventHandler<EventRoundStart>((@event, info) =>
        {
            if (GetGameRules() is { WarmupPeriod: false })
            {
                _isShuffleEnabled = false;

                if (_currentVoteType != VoteType.None)
                {
                    RefreshVoteCooldown(_currentVoteType);
                    _currentVoteType = VoteType.None;
                    voteHandler.CancelVote();
                    Server.PrintToChatAll($" {Prefix} 比賽已正式開始，{ChatColors.Green}投票{ChatColors.White} 被 {ChatColors.Orange}強制{ChatColors.White} 取消");
                }

                // 修正：若換圖倒數途中比賽已正式開打，立即終止換圖並歸零 _isMapChanging 避免軟鎖
                if (_isMapChanging)
                {
                    _mapChangeTimer?.Kill();
                    _mapChangeTimer = null;
                    _isMapChanging = false;
                    Server.PrintToChatAll($" {Prefix} {ChatColors.Yellow}換 圖 終 止！{ChatColors.White}比 賽 已 經 開 始。");
                }
            }
            return HookResult.Continue;
        });

        RegisterListener<Listeners.OnMapStart>(mapName =>
        {
            _cachedGameRulesProxy = null;
            _mapChangeTimer?.Kill();
            _mapChangeTimer = null;
            voteHandler.ResetOnMapChange();
            _isMapChanging = false;
            _isShuffleEnabled = false;
            _currentVoteType = VoteType.None;
            _lastMapVoteTime = -9999.0;
            _lastShuffleVoteTime = -9999.0;
            Array.Clear(_pendingRtvArgs);
        });

        RegisterEventHandler<EventVoteCast>((@event, info) =>
        {
            voteHandler.VoteCast(@event);
            return HookResult.Continue;
        });
    }

    public override void Unload(bool hotReload)
    {
        _mapChangeTimer?.Kill();
        _mapChangeTimer = null;

        if (_currentVoteType != VoteType.None)
        {
            _currentVoteType = VoteType.None;
            voteHandler?.CancelVote();
        }

        voteHandler?.ResetOnMapChange();
        _isMapChanging = false;
        _isShuffleEnabled = false;
        _cachedGameRulesProxy = null;
        Array.Clear(_pendingRtvArgs);
    }

    private HookResult OnPlayerSay(CCSPlayerController? player, CommandInfo info)
    {
        if (player is not { IsValid: true, IsBot: false, IsHLTV: false }) return HookResult.Continue;

        ReadOnlySpan<char> textSpan = info.GetArg(1).AsSpan().Trim('"').Trim();
        if (textSpan.IsEmpty) return HookResult.Continue;

        if (IsReadyCommand(textSpan))
        {
            if (_currentVoteType != VoteType.None || _isMapChanging)
            {
                if (_isMapChanging)
                {
                    player.PrintToChat($" {Prefix} {ChatColors.Red}地 圖 即 將 更 換，禁 止 輸 入 準 備 指令{ChatColors.White}");
                    player.PrintToCenter("地 圖 即 將 更 換 ， 禁 止 輸 入 .R");
                }
                else
                {
                    player.PrintToChat($" {Prefix} 投票進行中 {ChatColors.Green} [ F 1 是 ]{ChatColors.White} 或 {ChatColors.DarkRed}[ F 2 否 ] {ChatColors.White}投票結束再準備");
                    player.PrintToCenter("請 投 票 結 束 ， 再 輸 入 .R 準 備");
                }
                return HookResult.Stop;
            }
        }

        if (IsVoteStartCommand(textSpan))
        {
            if (_isMapChanging)
            {
                player.PrintToChat($" {Prefix} {ChatColors.Red}地 圖 即 將 更 換，無 法 發 起 投 票{ChatColors.White}");
                player.PrintToCenter("地 圖 即 將 更 換 ， 無 法 發 起 投 票");
                return HookResult.Stop;
            }
        }

        // 修正：檢查空白邊界避免 .rtv123 誤觸，且參數走內部陣列傳遞，絕不拼入 Server.ExecuteCommand
        if (textSpan.Equals(".rtv", StringComparison.OrdinalIgnoreCase) ||
            textSpan.StartsWith(".rtv ", StringComparison.OrdinalIgnoreCase))
        {
            int slot = player.Slot;
            if (slot < 0 || slot >= _pendingRtvArgs.Length) return HookResult.Handled;

            int spaceIndex = textSpan.IndexOf(' ');
            if (spaceIndex == -1)
            {
                _pendingRtvArgs[slot] = string.Empty;
            }
            else
            {
                ReadOnlySpan<char> rawArgSpan = textSpan[(spaceIndex + 1)..].Trim();
                if (rawArgSpan.Length > 64) rawArgSpan = rawArgSpan[..64];
                _pendingRtvArgs[slot] = rawArgSpan.IsEmpty ? string.Empty : rawArgSpan.ToString();
            }

            Server.ExecuteCommand($"css_slayer_vote_internal {slot} rtv");
            return HookResult.Handled;
        }

        if (textSpan.Equals(".vote", StringComparison.OrdinalIgnoreCase) ||
            textSpan.StartsWith(".vote ", StringComparison.OrdinalIgnoreCase))
        {
            int spaceIndex = textSpan.IndexOf(' ');
            ReadOnlySpan<char> argSpan = spaceIndex == -1 ? ReadOnlySpan<char>.Empty : textSpan[(spaceIndex + 1)..].Trim();

            if (argSpan.IsEmpty)
            {
                player.PrintToChat($" {Prefix} 投 票 系 統 說 明 {ChatColors.Silver}[ {ChatColors.Green}限 熱 身 階 段 使 用 {ChatColors.Silver}]{ChatColors.White}");
                player.PrintToChat($" {Prefix} 發 起 投 票 換 圖：請 輸 入 {ChatColors.Yellow}.rtv 地圖名稱{ChatColors.White}");
                player.PrintToChat($" {Prefix} 發 起 隨 機 分 隊：請 輸 入 {ChatColors.Yellow}.vote shuffle{ChatColors.White}");
                player.PrintToChat($" {Prefix} 取 消 隨 機 分 隊：請 輸 入 {ChatColors.Yellow}.vote unshuffle{ChatColors.White}");
                return HookResult.Handled;
            }

            if (argSpan.Equals("shuffle", StringComparison.OrdinalIgnoreCase))
            {
                Server.ExecuteCommand($"css_slayer_vote_internal {player.Slot} shuffle");
                return HookResult.Handled;
            }
            if (argSpan.Equals("unshuffle", StringComparison.OrdinalIgnoreCase))
            {
                Server.ExecuteCommand($"css_slayer_vote_internal {player.Slot} unshuffle");
                return HookResult.Handled;
            }

            player.PrintToChat($" {Prefix} 無 效 指 令！請 輸 入 {ChatColors.Yellow}.vote{ChatColors.White} 或 {ChatColors.Yellow}.rtv{ChatColors.White} 查 看 說 明");
            return HookResult.Handled;
        }

        return HookResult.Continue;
    }

    private static bool IsReadyCommand(ReadOnlySpan<char> text)
    {
        return text.Equals(".r", StringComparison.OrdinalIgnoreCase) ||
               text.Equals(".ready", StringComparison.OrdinalIgnoreCase) ||
               text.Equals(".ur", StringComparison.OrdinalIgnoreCase) ||
               text.Equals(".unready", StringComparison.OrdinalIgnoreCase) ||
               text.Equals(".notready", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVoteStartCommand(ReadOnlySpan<char> text)
    {
        return text.Equals(".rtv", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith(".rtv ", StringComparison.OrdinalIgnoreCase) ||
               text.Equals(".vote", StringComparison.OrdinalIgnoreCase) ||
               text.StartsWith(".vote ", StringComparison.OrdinalIgnoreCase);
    }

    // 修正：鎖死僅限伺服器內部呼叫 (caller == null)，防止玩家在控制台冒充他人 Slot 或繞過 MatchZy 攔截
    [ConsoleCommand("css_slayer_vote_internal", "Internal vote proxy")]
    public void OnInternalVote(CCSPlayerController? caller, CommandInfo info)
    {
        if (caller != null) return;

        if (!int.TryParse(info.GetArg(1), out int slot) || slot < 0 || slot >= _pendingRtvArgs.Length) return;
        var player = Utilities.GetPlayerFromSlot(slot);
        if (player is not { IsValid: true, IsBot: false, IsHLTV: false }) return;

        string action = info.GetArg(2).ToLowerInvariant();

        if (action == "rtv")
        {
            string mapArg = _pendingRtvArgs[slot];
            _pendingRtvArgs[slot] = string.Empty;
            if (string.IsNullOrEmpty(mapArg) && info.ArgCount > 3)
            {
                mapArg = info.GetArg(3);
            }
            string[] args = string.IsNullOrEmpty(mapArg) ? [".rtv"] : [".rtv", mapArg];
            ExecuteRtvLogic(player, args);
        }
        else if (action == "shuffle")
        {
            ExecuteShuffleVoteLogic(player);
        }
        else if (action == "unshuffle")
        {
            ExecuteUnshuffleVoteLogic(player);
        }
    }

    private void ExecuteRtvLogic(CCSPlayerController player, string[] args)
    {
        if (args.Length < 2)
        {
            player.PrintToChat($" {Prefix} 投 票 說 明 {ChatColors.Silver}[ {ChatColors.Green}限 熱 身 階 段 使 用 {ChatColors.Silver}]{ChatColors.White}");
            player.PrintToChat($" {Prefix} 使 用 方 法： {ChatColors.Yellow}.rtv de_mirage{ChatColors.White}");
            player.PrintToChat($" {Prefix} 可 用 地 圖： {ChatColors.Yellow}{string.Join(", ", _allowedMaps)}{ChatColors.White}");
            return;
        }

        if (!PassCommonVoteChecks(player, VoteType.MapChange)) return;

        string inputMap = args[1].Trim();

        if (!_allowedMaps.TryGetValue(inputMap, out string? matchedMap))
        {
            player.PrintToChat($" {Prefix} 伺 服 器 不 支 援 地 圖 [{inputMap}] ！");
            player.PrintToChat($" {Prefix} 可 用 地 圖： {ChatColors.Yellow}{string.Join(", ", _allowedMaps)}");
            return;
        }

        if (!voteHandler.Init())
        {
            player.PrintToChat($" {Prefix} {ChatColors.Red}投 票 系 統 尚 未 就 緒，請 稍 後 再 試");
            return;
        }

        _targetMap = matchedMap;
        _currentVoteType = VoteType.MapChange;

        if (!voteHandler.SendYesNoVoteToAll(Config.VoteDurationSeconds, player.Slot, "#SFUI_vote_changelevel", _targetMap, VoteResultCallback, VoteHandlerCallback, activeTeamsOnly: true))
        {
            _currentVoteType = VoteType.None;
            player.PrintToChat($" {Prefix} {ChatColors.Red}投 票 發 起 失 敗，請 稍 後 再 試");
            return;
        }

        _lastMapVoteTime = Server.CurrentTime;
        Server.PrintToChatAll($" {Prefix} 玩 家 {ChatColors.Green}{player.PlayerName}{ChatColors.White} 發 起 了 投 票 換 圖 至 {ChatColors.Green}{_targetMap}{ChatColors.White}");
    }

    private void ExecuteShuffleVoteLogic(CCSPlayerController player)
    {
        if (!PassCommonVoteChecks(player, VoteType.Shuffle)) return;

        if (!voteHandler.Init())
        {
            player.PrintToChat($" {Prefix} {ChatColors.Red}投 票 系 統 尚 未 就 緒，請 稍 後 再 試");
            return;
        }

        _currentVoteType = VoteType.Shuffle;

        if (!voteHandler.SendYesNoVoteToAll(Config.VoteDurationSeconds, player.Slot, "#SFUI_vote_scramble_teams", "", VoteResultCallback, VoteHandlerCallback, activeTeamsOnly: true))
        {
            _currentVoteType = VoteType.None;
            player.PrintToChat($" {Prefix} {ChatColors.Red}投 票 發 起 失 敗，請 稍 後 再 試");
            return;
        }

        _lastShuffleVoteTime = Server.CurrentTime;
        Server.PrintToChatAll($" {Prefix} 玩 家 {ChatColors.Green}{player.PlayerName}{ChatColors.White} 發 起 了 {ChatColors.Lime}隨 機 分 隊{ChatColors.White} 投 票");
    }

    private void ExecuteUnshuffleVoteLogic(CCSPlayerController player)
    {
        if (!PassCommonVoteChecks(player, VoteType.Unshuffle)) return;

        if (!voteHandler.Init())
        {
            player.PrintToChat($" {Prefix} {ChatColors.Red}投 票 系 統 尚 未 就 緒，請 稍 後 再 試");
            return;
        }

        _currentVoteType = VoteType.Unshuffle;

        if (!voteHandler.SendYesNoVoteToAll(Config.VoteDurationSeconds, player.Slot, "#SFUI_Scoreboard_Undo", "", VoteResultCallback, VoteHandlerCallback, activeTeamsOnly: true))
        {
            _currentVoteType = VoteType.None;
            player.PrintToChat($" {Prefix} {ChatColors.Red}投 票 發 起 失 敗，請 稍 後 再 試");
            return;
        }

        _lastShuffleVoteTime = Server.CurrentTime;
        Server.PrintToChatAll($" {Prefix} 玩 家 {ChatColors.Green}{player.PlayerName}{ChatColors.White} 發 起 了 {ChatColors.LightRed}取 消 隨 機 分 隊{ChatColors.White} 投 票");
    }

    private bool PassCommonVoteChecks(CCSPlayerController player, VoteType requestedType)
    {
        if (player.TeamNum != (byte)CsTeam.Terrorist && player.TeamNum != (byte)CsTeam.CounterTerrorist)
        {
            player.PrintToChat($" {Prefix} {ChatColors.Yellow}只 有 在 CT 或 T 的 玩 家 才 能 發 起 投 票");
            return false;
        }

        if (_isMapChanging)
        {
            player.PrintToChat($" {Prefix} {ChatColors.Yellow}地 圖 即 將 更 換，請 稍 候");
            return false;
        }

        if (_currentVoteType != VoteType.None || voteHandler.IsVoteInProgress())
        {
            player.PrintToChat($" {Prefix} {ChatColors.Yellow}當 前 已 有 投 票 正 在 進 行 中，請 稍 後 再 試");
            return false;
        }

        if (GetGameRules() is not { WarmupPeriod: true })
        {
            player.PrintToChat($" {Prefix} 投 票 系 統 只 能 在{ChatColors.Yellow} 暖 場 時 間 {ChatColors.White}內 使 用");
            player.PrintToCenter("比 賽 進 行 中 ， 禁 止 發 起 投 票");
            return false;
        }

        if (requestedType == VoteType.Shuffle && _isShuffleEnabled)
        {
            player.PrintToChat($" {Prefix} {ChatColors.Lime}目 前 已 開 啟 隨 機 分 隊{ChatColors.White}，不 需 重 複 投 票（取 消 請 輸 入 {ChatColors.Yellow}.vote unshuffle{ChatColors.White}）");
            return false;
        }

        if (requestedType == VoteType.Unshuffle && !_isShuffleEnabled)
        {
            player.PrintToChat($" {Prefix} {ChatColors.Yellow}目 前 尚 未 開 啟 隨 機 分 隊{ChatColors.White}，無 需 取 消");
            return false;
        }

        int activePlayerCount = GetActivePlayerCount();
        if (activePlayerCount < Config.MinPlayersRequired)
        {
            player.PrintToChat($" {Prefix} 人 數 不 足！需 要 {ChatColors.Green}{Config.MinPlayersRequired} 人 {ChatColors.White}以 上 才 能 發 起 投 票");
            return false;
        }

        double currentTime = Server.CurrentTime;
        double targetLastTime = (requestedType == VoteType.MapChange) ? _lastMapVoteTime : _lastShuffleVoteTime;
        string voteTypeName = (requestedType == VoteType.MapChange) ? "換 圖" : "隊 伍 洗 牌";

        if (currentTime - targetLastTime < Config.VoteCooldownSeconds)
        {
            int timeLeft = (int)Math.Ceiling(Config.VoteCooldownSeconds - (currentTime - targetLastTime));
            player.PrintToChat($" {Prefix} {voteTypeName}投 票 冷 卻 中，請 等 待 {ChatColors.Green}{timeLeft} {ChatColors.White}秒 後 再 試");
            return false;
        }

        return true;
    }

    private bool VoteResultCallback(YesNoVoteInfo info)
    {
        VoteType finishedVoteType = _currentVoteType;
        int voterBase = info.num_clients > 0 ? info.num_clients : GetActivePlayerCount();
        bool isVotePassed = false;

        if (finishedVoteType == VoteType.MapChange)
        {
            isVotePassed = info.yes_votes > info.no_votes;
        }
        else if (finishedVoteType == VoteType.Shuffle || finishedVoteType == VoteType.Unshuffle)
        {
            int requiredVotes = (int)Math.Ceiling(voterBase * Config.RequiredVotePercentage);
            isVotePassed = info.yes_votes >= requiredVotes;
        }

        if (isVotePassed)
        {
            if (finishedVoteType == VoteType.MapChange)
            {
                _isMapChanging = true;
                Server.PrintToChatAll($" {Prefix} 投 票 通 過！ {ChatColors.Green}5 秒 {ChatColors.White}後 更 換 地 圖 至 {ChatColors.Green}{_targetMap}");

                foreach (var p in Utilities.GetPlayers())
                {
                    if (p is { IsValid: true, IsBot: false, IsHLTV: false })
                    {
                        p.PrintToCenter($"投 票 通 過：5 秒 後 更 換 地 圖 {_targetMap}");
                    }
                }

                string mapCmd = _targetMap;
                _mapChangeTimer?.Kill();
                // 修正：對齊公告為 5 秒、加上 STOP_ON_MAPCHANGE，且若中止換圖確實歸零 _isMapChanging
                _mapChangeTimer = AddTimer(5.0f, () =>
                {
                    _mapChangeTimer = null;
                    if (GetGameRules() is { WarmupPeriod: true })
                    {
                        Server.ExecuteCommand($"changelevel {mapCmd}");
                    }
                    else
                    {
                        _isMapChanging = false;
                        Server.PrintToChatAll($" {Prefix} {ChatColors.Yellow}換 圖 終 止！{ChatColors.White}比 賽 已 經 開 始。");
                    }
                }, TimerFlags.STOP_ON_MAPCHANGE);
            }
            else if (finishedVoteType == VoteType.Shuffle)
            {
                _isShuffleEnabled = true;
                Server.PrintToChatAll($" {Prefix} 投 票 通 過「 {ChatColors.Lime}已 開 啟 隨 機 隊 伍 分 配 {ChatColors.Default}」 將 自 動 洗 牌");

                foreach (var p in Utilities.GetPlayers())
                {
                    if (p is { IsValid: true, IsBot: false, IsHLTV: false, TeamNum: 2 or 3 })
                    {
                        p.PrintToCenter("投 票 通 過：已 開 啟 隨 機 隊 伍 分 配");
                    }
                }

                Server.ExecuteCommand("css_shuffle");
            }
            else if (finishedVoteType == VoteType.Unshuffle)
            {
                _isShuffleEnabled = false;
                Server.PrintToChatAll($" {Prefix} 投 票 通 過「 {ChatColors.LightRed}已 取 消 隨 機 隊 伍 分 配 {ChatColors.Default}」 維 持 隊 伍 不 變");

                foreach (var p in Utilities.GetPlayers())
                {
                    if (p is { IsValid: true, IsBot: false, IsHLTV: false, TeamNum: 2 or 3 })
                    {
                        p.PrintToCenter("投 票 通 過：已 取 消 隨 機 隊 伍 分 配");
                    }
                }

                Server.ExecuteCommand("css_unshuffle");
            }

            RefreshVoteCooldown(finishedVoteType);
            _currentVoteType = VoteType.None;
            return true;
        }
        else
        {
            if (finishedVoteType == VoteType.Shuffle || finishedVoteType == VoteType.Unshuffle)
            {
                string voteName = finishedVoteType == VoteType.Shuffle ? "洗 牌" : "取 消 洗 牌";
                string requiredPercentText = $"{Math.Round(Config.RequiredVotePercentage * 100)}%";
                Server.PrintToChatAll($" {Prefix} {voteName} 投 票 失 敗！需 達 {ChatColors.Green}{requiredPercentText}{ChatColors.Default} 玩 家 同 意");
            }
            else if (finishedVoteType == VoteType.MapChange)
            {
                Server.PrintToChatAll($" {Prefix} {ChatColors.Lime}換 圖 投 票{ChatColors.White} 失 敗，將 維 持 當 前 地 圖");
            }

            RefreshVoteCooldown(finishedVoteType);
            _currentVoteType = VoteType.None;
            return false;
        }
    }

    private void VoteHandlerCallback(YesNoVoteAction action, int param1, int param2)
    {
        switch (action)
        {
            case YesNoVoteAction.VoteAction_Start:
                Server.PrintToChatAll($" {Prefix} 投 票 開 始！請 在 左 上 角 選 擇{ChatColors.Green} [ F 1 是 ]{ChatColors.White} 或 {ChatColors.DarkRed}[ F 2 否 ]");
                break;
            case YesNoVoteAction.VoteAction_Vote:
                break;
            case YesNoVoteAction.VoteAction_End:
                if ((YesNoVoteEndReason)param1 == YesNoVoteEndReason.VoteEnd_Cancelled)
                {
                    if (_currentVoteType != VoteType.None)
                    {
                        RefreshVoteCooldown(_currentVoteType);
                        _currentVoteType = VoteType.None;
                        Server.PrintToChatAll($" {Prefix} {ChatColors.Orange}投 票 已 被 系 統 取 消");
                    }
                }
                break;
        }
    }

    #region Helpers
    private void RefreshVoteCooldown(VoteType voteType)
    {
        if (voteType == VoteType.MapChange)
        {
            _lastMapVoteTime = Server.CurrentTime;
        }
        else if (voteType == VoteType.Shuffle || voteType == VoteType.Unshuffle)
        {
            _lastShuffleVoteTime = Server.CurrentTime;
        }
    }

    private CCSGameRules? GetGameRules()
    {
        if (_cachedGameRulesProxy is { IsValid: true, GameRules: not null })
        {
            return _cachedGameRulesProxy.GameRules;
        }

        foreach (var entity in Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules"))
        {
            if (entity is { IsValid: true, GameRules: not null } proxy)
            {
                _cachedGameRulesProxy = proxy;
                return proxy.GameRules;
            }
        }
        return null;
    }

    private int GetActivePlayerCount()
    {
        int count = 0;
        foreach (var p in Utilities.GetPlayers())
        {
            if (p is { IsValid: true, IsBot: false, IsHLTV: false, TeamNum: 2 or 3 })
            {
                count++;
            }
        }
        return count;
    }

    private string ReplaceColorTags(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;

        return input
            .Replace("{Prefix}", Prefix, StringComparison.OrdinalIgnoreCase)
            .Replace("{White}", ChatColors.White.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{Green}", ChatColors.Green.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{Lime}", ChatColors.Lime.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{Red}", ChatColors.Red.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{LightRed}", ChatColors.LightRed.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{DarkRed}", ChatColors.DarkRed.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{Orange}", ChatColors.Orange.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{Yellow}", ChatColors.Yellow.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{Blue}", ChatColors.Blue.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{Silver}", ChatColors.Silver.ToString(), StringComparison.OrdinalIgnoreCase);
    }
    #endregion
}
