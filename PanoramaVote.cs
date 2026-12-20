using System;
using System.Collections.Generic;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using CounterStrikeSharp.API.Modules.Events;
using CounterStrikeSharp.API.Modules.UserMessages;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Timers;

namespace PanoramaVote;

public enum CastVote
{
    VOTE_NOTINCLUDED = -1,
    VOTE_OPTION1,  // Use this for Yes
    VOTE_OPTION2,  // Use this for No
    VOTE_OPTION3,
    VOTE_OPTION4,
    VOTE_OPTION5,
    VOTE_UNCAST = 5
}

public enum YesNoVoteEndReason
{
    VoteEnd_AllVotes,  // All possible votes were cast
    VoteEnd_TimeUp,    // Time ran out
    VoteEnd_Cancelled  // The vote got cancelled
}

public enum YesNoVoteAction
{
    VoteAction_Start,  // nothing passed
    VoteAction_Vote,   // param1 = client slot, param2 = choice (VOTE_OPTION1 = yes, VOTE_OPTION2 = no)
    VoteAction_End     // param1 = YesNoVoteEndReason reason why the vote ended
}

public class YesNoVoteInfo
{
    public int num_votes;                // Number of votes tallied in total
    public int yes_votes;                // Number of votes for yes
    public int no_votes;                 // Number of votes for no
    public int num_clients;              // Number of clients who could vote
    public Dictionary<int, (int, int)> clientInfo = new Dictionary<int, (int, int)>();
}

public class VoteConstants
{
    public const int VOTE_CALLER_SERVER = 99;
    public const int VOTE_NOTINCLUDED = -1;
    public const int VOTE_UNCAST = 5;
    public const int MAXPLAYERS = 64;
}

public delegate void YesNoVoteHandler(YesNoVoteAction action, int param1, int param2);
public delegate bool YesNoVoteResult(YesNoVoteInfo info);

public class CPanoramaVote
{
    private int m_iVoteCount = 0;
    private bool m_bIsVoteInProgress = false;
    private YesNoVoteHandler? m_VoteHandler = null;
    private YesNoVoteResult? m_VoteResult = null;
    private int m_iVoterCount;
    private readonly int[] m_iVoters = new int[VoteConstants.MAXPLAYERS];
    private int m_iCurrentVoteCaller;
    private string m_szCurrentVoteTitle = string.Empty;
    private string m_szCurrentVoteDetailStr = string.Empty;
    private CVoteController? VoteController = null;
    private RecipientFilter CurrentVotefilter = new RecipientFilter();
    private CounterStrikeSharp.API.Modules.Timers.Timer? m_VoteTimer = null;
    private readonly YesNoVoteInfo m_VoteInfo = new YesNoVoteInfo();
    private readonly BasePlugin plugin;

    public CPanoramaVote(BasePlugin basePlugin)
    {
        plugin = basePlugin;
        RegisterCommands(basePlugin);
        Reset();
    }

    /// <summary>
    /// Resets the vote state, clearing any ongoing vote information.
    /// </summary>
    private void Reset(CVoteController? voteController = null)
    {
        m_VoteTimer?.Kill();
        m_VoteTimer = null;

        m_bIsVoteInProgress = false;
        m_VoteHandler = null;
        m_VoteResult = null;
        m_szCurrentVoteTitle = string.Empty;
        m_szCurrentVoteDetailStr = string.Empty;

        if (voteController is { IsValid: true })
        {
            for (int i = 0; i < VoteConstants.MAXPLAYERS; i++)
            {
                voteController.VotesCast[i] = (int)CastVote.VOTE_UNCAST;
            }

            voteController.VoteOptionCount[0] = 0;
            voteController.VoteOptionCount[1] = 0;
            voteController.VoteOptionCount[2] = 0;
            voteController.VoteOptionCount[3] = 0;
            voteController.VoteOptionCount[4] = 0;
        }
    }

    /// <summary>
    /// Clears stale vote state and timers across map changes or plugin unloads.
    /// </summary>
    public void ResetOnMapChange()
    {
        Reset();
        VoteController = null;
        m_iVoterCount = 0;
        for (int i = 0; i < VoteConstants.MAXPLAYERS; i++)
        {
            m_iVoters[i] = -1;
        }
        CurrentVotefilter.Clear();
    }

    /// <summary>
    /// Initializes the vote controller if a vote is not already in progress.
    /// </summary>
    public bool Init()
    {
        if (m_bIsVoteInProgress) return false;

        CVoteController? found = null;
        foreach (var entity in Utilities.FindAllEntitiesByDesignerName<CVoteController>("vote_controller"))
        {
            if (entity is { IsValid: true })
            {
                found = entity;
            }
        }

        VoteController = found;
        return VoteController is { IsValid: true };
    }

    /// <summary>
    /// Handles the event when a vote is cast by a player.
    /// </summary>
    public void VoteCast(GameEvent pEvent)
    {
        if (VoteController is not { IsValid: true } || !m_bIsVoteInProgress)
            return;

        if (m_VoteHandler != null)
        {
            IntPtr voterPtr = NativeAPI.GetEventPlayerController(pEvent.Handle, "userid");
            if (voterPtr != IntPtr.Zero)
            {
                var pVoter = new CCSPlayerController(voterPtr);
                if (pVoter.IsValid)
                {
                    m_VoteHandler(YesNoVoteAction.VoteAction_Vote, pVoter.Slot, NativeAPI.GetEventInt(pEvent.Handle, "vote_option"));
                }
            }
        }

        UpdateVoteCounts();
        CheckForEarlyVoteClose();
    }

    /// <summary>
    /// Removes a disconnected player from the current vote and re-checks early close.
    /// </summary>
    public void RemovePlayerFromVote(int iSlot)
    {
        if (!m_bIsVoteInProgress) return;
        if (iSlot < 0 || iSlot >= VoteConstants.MAXPLAYERS) return;

        bool found = false;
        for (int i = 0; i < m_iVoterCount; i++)
        {
            if (m_iVoters[i] == iSlot)
                found = true;
            else if (found)
                m_iVoters[i - 1] = m_iVoters[i];
        }

        if (!found) return;

        m_iVoterCount--;
        m_iVoters[m_iVoterCount] = -1;

        if (VoteController is { IsValid: true })
        {
            int cast = VoteController.VotesCast[iSlot];
            if (cast >= 0 && cast < 5 && cast != (int)CastVote.VOTE_UNCAST)
            {
                if (VoteController.VoteOptionCount[cast] > 0)
                    VoteController.VoteOptionCount[cast]--;

                VoteController.VotesCast[iSlot] = (int)CastVote.VOTE_UNCAST;
            }

            VoteController.PotentialVotes = m_iVoterCount;
            UpdateVoteCounts();
            CheckForEarlyVoteClose();
        }
    }

    /// <summary>
    /// Checks if a player is in the current vote pool.
    /// </summary>
    public bool IsPlayerInVotePool(int iSlot)
    {
        if (!m_bIsVoteInProgress)
            return false;

        if (iSlot < 0 || iSlot >= VoteConstants.MAXPLAYERS)
            return false;

        for (int i = 0; i < m_iVoterCount; i++)
        {
            if (m_iVoters[i] == iSlot)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Redraws the vote UI for a specific client in the active vote pool.
    /// </summary>
    public bool RedrawVoteToClient(int iSlot)
    {
        if (VoteController is not { IsValid: true } || !m_bIsVoteInProgress)
            return false;

        if (!IsPlayerInVotePool(iSlot))
            return false;

        int myVote = VoteController.VotesCast[iSlot];
        if (myVote >= 0 && myVote < 5 && myVote != (int)CastVote.VOTE_UNCAST)
        {
            if (VoteController.VoteOptionCount[myVote] > 0)
                VoteController.VoteOptionCount[myVote]--;

            VoteController.VotesCast[iSlot] = (int)CastVote.VOTE_UNCAST;
            UpdateVoteCounts();
        }

        SendVoteStartUM(new RecipientFilter(iSlot));
        return true;
    }

    /// <summary>
    /// Updates the vote counts and fires a vote changed event.
    /// </summary>
    public void UpdateVoteCounts()
    {
        if (VoteController is not { IsValid: true }) return;

        var pEventPtr = NativeAPI.CreateEvent("vote_changed", true);

        NativeAPI.SetEventInt(pEventPtr, "vote_option1", VoteController.VoteOptionCount[0]);
        NativeAPI.SetEventInt(pEventPtr, "vote_option2", VoteController.VoteOptionCount[1]);
        NativeAPI.SetEventInt(pEventPtr, "vote_option3", VoteController.VoteOptionCount[2]);
        NativeAPI.SetEventInt(pEventPtr, "vote_option4", VoteController.VoteOptionCount[3]);
        NativeAPI.SetEventInt(pEventPtr, "vote_option5", VoteController.VoteOptionCount[4]);
        NativeAPI.SetEventInt(pEventPtr, "potentialVotes", m_iVoterCount);

        NativeAPI.FireEvent(pEventPtr, false);
    }

    /// <summary>
    /// Checks if a vote is currently in progress.
    /// </summary>
    public bool IsVoteInProgress()
    {
        return m_bIsVoteInProgress;
    }

    /// <summary>
    /// Starts a new Yes/No vote for specific players.
    /// </summary>
    public bool SendYesNoVote(float flDuration, int iCaller, string sVoteTitle, string sDetailStr, RecipientFilter pFilter, YesNoVoteResult resultCallback, YesNoVoteHandler? handler = null)
    {
        if (VoteController is not { IsValid: true })
            return false;

        if (m_bIsVoteInProgress)
        {
            Console.WriteLine("[Vote Error] A vote is already in progress.");
            return false;
        }

        if (pFilter.Count <= 0)
            return false;

        if (resultCallback == null)
            return false;

        Reset(VoteController);

        Console.WriteLine($"[Vote Start] Starting a new vote [id:{m_iVoteCount}]. Duration:{flDuration} Caller:{iCaller} NumClients:{pFilter.Count}");

        m_bIsVoteInProgress = true;
        CurrentVotefilter = pFilter;
        InitVoters(pFilter);

        if (m_iVoterCount <= 0)
        {
            m_bIsVoteInProgress = false;
            return false;
        }

        VoteController.PotentialVotes = m_iVoterCount;
        VoteController.ActiveIssueIndex = 2;

        m_VoteResult = resultCallback;
        m_VoteHandler = handler;

        m_iCurrentVoteCaller = iCaller;
        m_szCurrentVoteTitle = sVoteTitle;
        m_szCurrentVoteDetailStr = sDetailStr;

        UpdateVoteCounts();
        SendVoteStartUM(pFilter);

        m_VoteHandler?.Invoke(YesNoVoteAction.VoteAction_Start, 0, 0);

        int voteNum = m_iVoteCount;
        m_VoteTimer = plugin.AddTimer(flDuration, () =>
        {
            m_VoteTimer = null;
            if (m_bIsVoteInProgress && voteNum == m_iVoteCount)
                EndVote(YesNoVoteEndReason.VoteEnd_TimeUp);
        }, TimerFlags.STOP_ON_MAPCHANGE);

        return true;
    }

    /// <summary>
    /// Starts a new Yes/No vote for active players (T/CT only by default to match warmup vote rules).
    /// </summary>
    public bool SendYesNoVoteToAll(float flDuration, int iCaller, string sVoteTitle, string sDetailStr, YesNoVoteResult resultCallback, YesNoVoteHandler? handler = null, bool activeTeamsOnly = true)
    {
        CurrentVotefilter.Clear();

        foreach (var player in Utilities.GetPlayers())
        {
            if (player is not { IsValid: true, IsBot: false, IsHLTV: false, Connected: PlayerConnectedState.Connected })
                continue;

            if (activeTeamsOnly && player.TeamNum is not (2 or 3))
                continue;

            CurrentVotefilter.Add(player);
        }

        return SendYesNoVote(flDuration, iCaller, sVoteTitle, sDetailStr, CurrentVotefilter, resultCallback, handler);
    }

    private void SendVoteStartUM(RecipientFilter pFilter)
    {
        UserMessage voteStart = UserMessage.FromId(346); // CS_UM_VoteStart = 346
        voteStart.SetInt("team", -1);
        voteStart.SetInt("player_slot", m_iCurrentVoteCaller);
        voteStart.SetInt("vote_type", -1);
        voteStart.SetString("disp_str", m_szCurrentVoteTitle);
        voteStart.SetString("details_str", m_szCurrentVoteDetailStr);
        voteStart.SetBool("is_yes_no_vote", true);

        voteStart.Send(pFilter);
    }

    private void InitVoters(RecipientFilter pFilter)
    {
        m_iVoterCount = 0;
        for (int i = 0; i < VoteConstants.MAXPLAYERS; i++)
        {
            m_iVoters[i] = -1;
        }

        int j = 0;
        int limit = pFilter.Count < VoteConstants.MAXPLAYERS ? pFilter.Count : VoteConstants.MAXPLAYERS;
        for (int i = 0; i < limit; i++)
        {
            var p = pFilter[i];
            if (p != null && p.IsValid && p.Slot >= 0 && p.Slot < VoteConstants.MAXPLAYERS)
            {
                m_iVoters[j] = p.Slot;
                j++;
            }
        }
        m_iVoterCount = j;
    }

    private void CheckForEarlyVoteClose()
    {
        if (VoteController is not { IsValid: true } || !m_bIsVoteInProgress) return;

        int voteNum = m_iVoteCount;
        if (m_iVoterCount <= 0)
        {
            Server.NextFrame(() =>
            {
                if (m_bIsVoteInProgress && voteNum == m_iVoteCount)
                    EndVote(YesNoVoteEndReason.VoteEnd_Cancelled);
            });
            return;
        }

        int votes = VoteController.VoteOptionCount[(int)CastVote.VOTE_OPTION1] + VoteController.VoteOptionCount[(int)CastVote.VOTE_OPTION2];
        if (votes >= m_iVoterCount)
        {
            Server.NextFrame(() =>
            {
                if (m_bIsVoteInProgress && voteNum == m_iVoteCount)
                    EndVote(YesNoVoteEndReason.VoteEnd_AllVotes);
            });
        }
    }

    /// <summary>
    /// Cancels the current vote.
    /// </summary>
    public void CancelVote()
    {
        if (!m_bIsVoteInProgress)
            return;

        EndVote(YesNoVoteEndReason.VoteEnd_Cancelled);
    }

    private void EndVote(YesNoVoteEndReason reason)
    {
        if (!m_bIsVoteInProgress)
            return;

        m_bIsVoteInProgress = false;
        m_VoteTimer?.Kill();
        m_VoteTimer = null;

        switch (reason)
        {
            case YesNoVoteEndReason.VoteEnd_AllVotes:
                Console.WriteLine($"[Vote Ending] [id:{m_iVoteCount}] All possible players voted.");
                break;
            case YesNoVoteEndReason.VoteEnd_TimeUp:
                Console.WriteLine($"[Vote Ending] [id:{m_iVoteCount}] Time ran out.");
                break;
            case YesNoVoteEndReason.VoteEnd_Cancelled:
                Console.WriteLine($"[Vote Ending] [id:{m_iVoteCount}] The vote has been cancelled.");
                break;
        }

        if (m_iVoteCount == 99)
            m_iVoteCount = 0;
        else
            m_iVoteCount++;

        YesNoVoteHandler? voteHandler = m_VoteHandler;
        YesNoVoteResult? voteResult = m_VoteResult;
        m_VoteHandler = null;
        m_VoteResult = null;

        if (VoteController is not { IsValid: true })
        {
            voteHandler?.Invoke(YesNoVoteAction.VoteAction_End, (int)YesNoVoteEndReason.VoteEnd_Cancelled, 0);
            SendVoteFailed(YesNoVoteEndReason.VoteEnd_Cancelled);
            return;
        }

        voteHandler?.Invoke(YesNoVoteAction.VoteAction_End, (int)reason, 0);

        if (voteResult == null || reason == YesNoVoteEndReason.VoteEnd_Cancelled)
        {
            VoteController.ActiveIssueIndex = -1;
            SendVoteFailed(reason);
            return;
        }

        m_VoteInfo.clientInfo.Clear();
        m_VoteInfo.num_clients = m_iVoterCount;
        m_VoteInfo.yes_votes = VoteController.VoteOptionCount[(int)CastVote.VOTE_OPTION1];
        m_VoteInfo.no_votes = VoteController.VoteOptionCount[(int)CastVote.VOTE_OPTION2];
        m_VoteInfo.num_votes = m_VoteInfo.yes_votes + m_VoteInfo.no_votes;

        for (int i = 0; i < m_iVoterCount; i++)
        {
            int voterSlot = m_iVoters[i];
            if (voterSlot >= 0 && voterSlot < VoteConstants.MAXPLAYERS)
            {
                m_VoteInfo.clientInfo[i] = (voterSlot, VoteController.VotesCast[voterSlot]);
            }
            else
            {
                m_VoteInfo.clientInfo[i] = (-1, -1);
            }
        }

        // 投票結算完成，歸零引擎狀態避免影響後續投票
        VoteController.ActiveIssueIndex = -1;

        bool passed = voteResult(m_VoteInfo);
        if (passed)
            SendVotePassed("#SFUI_vote_passed_panorama_vote", "Vote Passed!");
        else
            SendVoteFailed(reason);
    }

    private void SendVoteFailed(YesNoVoteEndReason reason)
    {
        UserMessage voteFailed = UserMessage.FromId(348); // CS_UM_VoteFailed = 348
        voteFailed.SetInt("team", -1);
        voteFailed.SetInt("reason", (int)reason);

        RecipientFilter pFilter = new RecipientFilter();
        pFilter.AddAllPlayers();
        voteFailed.Send(pFilter);
    }

    private void SendVotePassed(string disp_str = "#SFUI_Vote_None", string details_str = "")
    {
        UserMessage votePass = UserMessage.FromId(347); // CS_UM_VotePass = 347
        votePass.SetInt("team", -1);
        votePass.SetInt("vote_type", 2);
        votePass.SetString("disp_str", disp_str);
        votePass.SetString("details_str", details_str);

        RecipientFilter pFilter = new RecipientFilter();
        pFilter.AddAllPlayers();
        votePass.Send(pFilter);
    }

    private void RegisterCommands(BasePlugin basePlugin)
    {
        basePlugin.AddCommand("css_cancelvote", "Cancel the current vote.", OnCancelVoteCMD);
        basePlugin.AddCommand("css_revote", "Change your vote in the ongoing vote.", OnReVoteCMD);
    }

    [RequiresPermissions("@css/root")]
    public void OnCancelVoteCMD(CCSPlayerController? player, CommandInfo info)
    {
        if (player == null || !player.IsValid)
            return;

        if (!m_bIsVoteInProgress)
        {
            player.PrintToChat($" {ChatColors.DarkRed}No vote is currently in progress.");
            return;
        }

        Console.WriteLine("[Vote Cancel] Vote has been cancelled.");
        CancelVote();
    }

    public void OnReVoteCMD(CCSPlayerController? player, CommandInfo info)
    {
        if (player == null || !player.IsValid)
            return;

        if (!m_bIsVoteInProgress)
        {
            player.PrintToChat($" {ChatColors.DarkRed}No vote is currently in progress.");
            return;
        }

        if (!IsPlayerInVotePool(player.Slot))
        {
            player.PrintToChat($" {ChatColors.DarkRed}You are not eligible to vote in the current vote.");
            return;
        }

        RedrawVoteToClient(player.Slot);
    }
}
