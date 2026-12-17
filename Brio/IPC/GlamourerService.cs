using Brio.Config;
using Brio.Game.Actor;
using Brio.Game.Core;
using Brio.Game.GPose;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using Glamourer.Api.Enums;
using Glamourer.Api.Helpers;
using Glamourer.Api.IpcSubscribers;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Brio.IPC;

public class GlamourerService : BrioIPC
{
    public override string Name { get; } = "Glamourer";

    public override bool IsAvailable
        => CheckStatus() == IPCStatus.Available;

    public override bool AllowIntegration
        => _configurationService.Configuration.IPC.AllowGlamourerIntegration;

    public override int APIMajor => 1;
    public override int APIMinor => 4;

    public override (int Major, int Minor) GetAPIVersion()
        => _glamourerApiVersion.Invoke();

    public override IDalamudPluginInterface GetPluginInterface()
        => _pluginInterface;

    //

    private readonly ConfigurationService _configurationService;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ActorRedrawService _redrawService;
    private readonly IFramework _framework;
    private readonly ICommandManager _commandManager;
    private readonly IObjectTable _gameObjects;
    private readonly DalamudService _dalamudService;
    private readonly GPoseService _gPoseService;

    //
    //

    public event Action<nint, StateFinalizationType>? OnGlamourerStateFinalized;

    private readonly EventSubscriber<nint, StateFinalizationType> _glamourerStateFinalizedSubscriber;
    private readonly EventSubscriber _glamourerInitializedSubscriber;
    private readonly ApiVersion _glamourerApiVersion;

    private readonly GetState _glamourerGetState;
    private readonly ApplyState _glamourerApplyState;
    private readonly RevertState _glamourerRevertCharacter;
    private readonly RevertStateName _glamourerRevertByName;
    private readonly GetStateBase64 _glamourerGetAllCustomization;

    private readonly UnlockState _glamourerUnlock;
    private readonly UnlockStateName _glamourerUnlockByName;

    private readonly GetDesignList _glamourerGetDesignList;
    private readonly ApplyDesign _glamourerApplyDesign;

    //

    private readonly uint LockCode = 0x6D617265;

    // Fork: Glamourer lock keys used by sync services. Mare Synchronos uses 'mare',
    // Loporrit Sync uses 'bnuy' and Mare Sempiterne uses 'sync' (read from their assemblies).
    public static readonly uint[] SyncLockKeys = [0x6D617265, 0x626E7579, 0x73796E63];

    public GlamourerService(IDalamudPluginInterface pluginInterface, GPoseService gPoseService, IObjectTable gameObjects, ICommandManager commandManager, DalamudService dalamudService, ConfigurationService configurationService, IFramework framework, ActorRedrawService redrawService)
    {
        _pluginInterface = pluginInterface;
        _configurationService = configurationService;
        _framework = framework;
        _redrawService = redrawService;
        _commandManager = commandManager;
        _dalamudService = dalamudService;
        _gameObjects = gameObjects;
        _gPoseService = gPoseService;

        _glamourerInitializedSubscriber = Initialized.Subscriber(_pluginInterface, OnConfigurationChanged);
        _glamourerStateFinalizedSubscriber = StateFinalized.Subscriber(_pluginInterface, HandleGlamourerStateFinalized);

        _glamourerApiVersion = new ApiVersion(_pluginInterface);

        _glamourerGetState = new GetState(_pluginInterface);
        _glamourerApplyState = new ApplyState(_pluginInterface);
        _glamourerRevertCharacter = new RevertState(_pluginInterface);

        _glamourerRevertByName = new RevertStateName(_pluginInterface);
        _glamourerGetAllCustomization = new GetStateBase64(_pluginInterface);
        _glamourerUnlock = new UnlockState(_pluginInterface);
        _glamourerUnlockByName = new UnlockStateName(_pluginInterface);

        _glamourerGetDesignList = new GetDesignList(_pluginInterface);
        _glamourerApplyDesign = new ApplyDesign(_pluginInterface);

        OnConfigurationChanged();

        _configurationService.OnConfigurationChanged += OnConfigurationChanged;
    }

    public void OpenGlamourer()
    {
        _commandManager.ProcessCommand("/glamourer");
    }

    private void HandleGlamourerStateFinalized(nint actorAddress, StateFinalizationType type)
    {
        Brio.Log.Debug($"Glamourer state finalized event received. Type: {type}");
        OnGlamourerStateFinalized?.Invoke(actorAddress, type);
    }

    public bool CheckForLock(IGameObject? character)
    {
        if(IsAvailable == false || character is null)
            return false;

        var (key, _) = _glamourerGetState.Invoke(character!.ObjectIndex);

        Brio.Log.Verbose("Glamourer CheckForLock... " + key);

        return key == GlamourerApiEc.InvalidKey;
    }

    public string GetState(IGameObject? character)
    {
        if(IsAvailable == false || character is null)
            return string.Empty;

        var (key, customization) = _glamourerGetAllCustomization.Invoke(character!.ObjectIndex);

        if(key is not GlamourerApiEc.Success || customization is null)
        {
            Brio.Log.Info($"Glamourer GetState was not Successful: {key}");
            return string.Empty;
        }

        return customization;
    }

    public bool CopyTo(IGameObject? character, IGameObject? targetCharacter)
    {
        if(IsAvailable == false || character is null || targetCharacter is null)
            return false;

        var (key, customization) = _glamourerGetState.Invoke(character!.ObjectIndex);

        if(key is not GlamourerApiEc.Success || customization is null)
        {
            Brio.Log.Info($"Glamourer CopyTo was not Successful: {key}");
            return false;
        }

        _glamourerApplyState.Invoke(customization, targetCharacter!.ObjectIndex);

        return true;
    }

    public bool UnlockAndRevertCharacterByName(string name)
    {
        if(IsAvailable == false || name.IsNullOrEmpty())
            return false;

        Brio.Log.Debug("Starting glamourer UnlockAndRevertByName...");

        var success = GlamourerApiEc.InvalidKey;
        foreach(var key in SyncLockKeys)
        {
            success = _glamourerUnlockByName.Invoke(name, key);
            if(success is GlamourerApiEc.Success) break;
        }

        if(success is not GlamourerApiEc.Success)
        {
            Brio.Log.Info($"Glamourer UnlockAndRevertCharacterByName was not Successful: {success}");
            return false;
        }

        return true;
    }

    public bool UnlockAndRevertCharacter(IGameObject? character)
    {
        if(IsAvailable == false || character is null)
            return false;

        Brio.Log.Debug("Starting glamourer UnlockAndRevert...");

        var success = GlamourerApiEc.InvalidKey;
        foreach(var key in SyncLockKeys)
        {
            success = _glamourerRevertCharacter.Invoke(character!.ObjectIndex, key);
            if(success is GlamourerApiEc.Success or GlamourerApiEc.NothingDone) break;
        }

        if(success is not (GlamourerApiEc.Success or GlamourerApiEc.NothingDone))
        {
            Brio.Log.Info($"Glamourer UnlockAndRevertCharacter was not Successful: {success}");
            return false;
        }

        return true;
    }

    // Fork: make a sync-locked actor editable without losing its synced look.
    // Sync services apply their state as fixed (forced) and locked, so Glamourer re-applies it over any change
    // Brio makes. Reverting would strip the synced look, so instead: read the current state with the sync key,
    // re-apply that same state with ApplyFlag.Once (manual, not forced, so later game-side changes win), then
    // unlock. The actor looks the same and Brio's edits stick.
    public async Task<bool> UnlockForEditAsync(IGameObject? character)
    {
        if(IsAvailable == false || character is null || CheckForLock(character) == false)
            return false;

        foreach(var key in SyncLockKeys)
        {
            var (ec, state) = _glamourerGetAllCustomization.Invoke(character.ObjectIndex, key);
            if(ec != GlamourerApiEc.Success || string.IsNullOrEmpty(state))
                continue;

            var applied = _glamourerApplyState.Invoke(state, character.ObjectIndex, key, ApplyFlag.Once | ApplyFlag.Equipment | ApplyFlag.Customization);
            var unlocked = _glamourerUnlock.Invoke(character.ObjectIndex, key);
            Brio.Log.Info($"Glamourer sync-lock released for edit: key {key:X8}, reapply {applied}, unlock {unlocked}");

            await _framework.RunOnTick(async () =>
            {
                await _redrawService.WaitForDrawing(character!);
            }, delayTicks: 3);

            return unlocked is GlamourerApiEc.Success or GlamourerApiEc.NothingDone;
        }

        Brio.Log.Info("Glamourer state is locked with an unknown key, cannot edit");
        return false;
    }

    public Task RevertCharacter(IGameObject? character)
    {
        if(IsAvailable == false || character is null)
            return Task.CompletedTask;

        Brio.Log.Debug("Starting glamourer Revert...");

        var success = _glamourerRevertCharacter.Invoke(character!.ObjectIndex);

        if(success == Glamourer.Api.Enums.GlamourerApiEc.InvalidKey)
        {
            Brio.Log.Info("Glamourer character was locked..");
            UnlockAndRevertCharacter(character);
            return Task.CompletedTask;
        }

        if(success == Glamourer.Api.Enums.GlamourerApiEc.Success)
        {
            Brio.Log.Debug("Glamourer revert Started");
            return _framework.RunOnTick(async () =>
            {
                await _redrawService.WaitForDrawing(character!);
                Brio.Log.Debug("Glamourer revert complete");
            }, delayTicks: 5);
        }

        return Task.CompletedTask;
    }

    public Dictionary<Guid, string>? GetDesignList()
    {
        if(IsAvailable == false)
            return null;

        return _glamourerGetDesignList.Invoke();
    }

    public async Task RevertByNameAsync(string name)
    {
        if(IsAvailable == false || _dalamudService.IsZoning) return;

        await _framework.RunOnFrameworkThread(() =>
        {
            RevertByName(name);

        }).ConfigureAwait(false);
    }

    public void SetState(IGameObject? character, string? customization)
    {
        if(IsAvailable == false || string.IsNullOrEmpty(customization)) return;
        try
        {
            _glamourerApplyState.Invoke(customization, character!.ObjectIndex);
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "Failed to apply Glamourer data");
        }
    }

    public void ApplyAllAsync(IGameObject? character, string? customization, Guid applicationId)
    {
        if(IsAvailable == false || string.IsNullOrEmpty(customization)) return;

        try
        {
            Brio.Log.Debug("[{appid}] Calling on IPC: GlamourerApplyAll", applicationId);
            _glamourerApplyState.Invoke(customization, character!.ObjectIndex, LockCode);
        }
        catch(Exception ex)
        {
            Brio.Log.Debug(ex, "[{appid}] Failed to apply Glamourer data", applicationId);
        }
    }

    public void RevertByName(string name)
    {
        if(IsAvailable == false || _dalamudService.IsZoning) return;

        try
        {
            _glamourerRevertByName.Invoke(name, LockCode);
            _glamourerUnlockByName.Invoke(name, LockCode);
            
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Error during Glamourer RevertByName");
        }
    }

    public async Task<string> GetCharacterCustomizationAsync(IntPtr character)
    {
        if(IsAvailable == false) return string.Empty;

        try
        {
            return await _framework.RunOnFrameworkThread(() =>
            {
                var gameObj = _gameObjects.CreateObjectReference(character);
                if(gameObj is ICharacter c)
                {
                    var (ec, state) = _glamourerGetAllCustomization!.Invoke(c.ObjectIndex);

                    // Fork: states locked by a sync service can only be read with its key.
                    if(ec == GlamourerApiEc.InvalidKey)
                    {
                        foreach(var key in SyncLockKeys)
                        {
                            (ec, state) = _glamourerGetAllCustomization!.Invoke(c.ObjectIndex, key);
                            if(ec == GlamourerApiEc.Success) break;
                        }
                    }

                    return state ?? string.Empty;
                }
                return string.Empty;
            }).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    public bool ApplyDesign(Guid design, IGameObject? character)
    {
        if(IsAvailable == false || character is null)
            return false;

        _glamourerApplyDesign.Invoke(design, character!.ObjectIndex);

        return true;
    }

    private void OnConfigurationChanged()
        => CheckStatus();

    public override void Dispose()
    {
        _configurationService.OnConfigurationChanged -= OnConfigurationChanged;

        _glamourerInitializedSubscriber.Dispose();
        _glamourerStateFinalizedSubscriber.Dispose();

        GC.SuppressFinalize(this);
    }
}
