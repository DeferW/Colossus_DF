/*
 * LuaCorp - This file is licensed under AGPLv3
 * Copyright (c) 2026 LuaCorp Contributors
 * See AGPLv3.txt for details.
 */
using Content.Server._EinsteinEngines.Language;
using Content.Shared._LuaM.ThroatSurgery;
using Content.Shared.Body.Events;
using Content.Shared.Body.Organ;
using Content.Shared.Corvax.TTS;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction.Events;
using Content.Shared.Inventory;
using Content.Shared.Speech;
using Robust.Shared.Prototypes;

namespace Content.Server._LuaM.ThroatSurgery;

public sealed partial class VocalModuleSystem : EntitySystem
{
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private LanguageSystem _languages = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;

    public override void Initialize()
    {
        SubscribeLocalEvent<VocalModuleComponent, UseInHandEvent>(OnUseInHand);
        SubscribeLocalEvent<VocalModuleComponent, OrganAddedToBodyEvent>(OnInstalled);
        SubscribeLocalEvent<VocalModuleComponent, OrganRemovedFromBodyEvent>(OnRemoved);
        SubscribeLocalEvent<VocalModuleMissingComponent, SpeakAttemptEvent>(OnSpeakAttempt);
        SubscribeLocalEvent<InstalledVocalModuleComponent, TransformSpeakerVoiceEvent>(OnTransformVoice,
            before: [typeof(InventorySystem)]);
        Subs.BuiEvents<VocalModuleComponent>(ThroatSurgeryUiKey.Module,
            subs => subs.Event<ThroatSurgerySelectVoiceMessage>(OnVoiceSelected));
    }

    private void OnUseInHand(Entity<VocalModuleComponent> ent, ref UseInHandEvent args)
    {
        if (!args.Handled && CanConfigure(ent, args.User))
            args.Handled = _ui.TryOpenUi(ent.Owner, ThroatSurgeryUiKey.Module, args.User);
    }

    private bool CanConfigure(EntityUid module, EntityUid user)
    {
        return TryComp<OrganComponent>(module, out var organ) &&
            organ.Body == null &&
            _hands.TryGetActiveItem(user, out var held) &&
            held == module;
    }

    private void OnVoiceSelected(Entity<VocalModuleComponent> ent, ref ThroatSurgerySelectVoiceMessage args)
    {
        if (!CanConfigure(ent, args.Actor) ||
            !_prototypes.TryIndex<TTSVoicePrototype>(args.Voice, out var voice) ||
            !voice.RoundStart)
            return;

        ent.Comp.Voice = voice.ID;
        _ui.CloseUi(ent.Owner, ThroatSurgeryUiKey.Module, args.Actor);
    }

    private void OnInstalled(Entity<VocalModuleComponent> ent, ref OrganAddedToBodyEvent args)
    {
        EnsureComp<InstalledVocalModuleComponent>(args.Body).Module = ent;
        RemComp<VocalModuleMissingComponent>(args.Body);
        _ui.CloseUi(ent.Owner, ThroatSurgeryUiKey.Module);
    }

    private void OnRemoved(Entity<VocalModuleComponent> ent, ref OrganRemovedFromBodyEvent args)
    {
        if (!TryComp<InstalledVocalModuleComponent>(args.OldBody, out var installed) || installed.Module != ent.Owner)
            return;

        RemComp<InstalledVocalModuleComponent>(args.OldBody);

        if (!TerminatingOrDeleted(args.OldBody))
            EnsureComp<VocalModuleMissingComponent>(args.OldBody);
    }

    private void OnSpeakAttempt(EntityUid uid, VocalModuleMissingComponent component, SpeakAttemptEvent args)
    {
        if (_languages.GetLanguage(uid).SpeechOverride.RequireSpeech)
            args.Cancel();
    }

    private void OnTransformVoice(EntityUid uid, InstalledVocalModuleComponent installed, TransformSpeakerVoiceEvent args)
    {
        if (GetVoice((uid, installed)) is { } voice)
            args.VoiceId = voice.Id;
    }

    public ProtoId<TTSVoicePrototype>? GetVoice(Entity<InstalledVocalModuleComponent?> entity)
    {
        return Resolve(entity, ref entity.Comp, false) &&
            TryComp<VocalModuleComponent>(entity.Comp.Module, out var module)
            ? module.Voice
            : null;
    }
}
