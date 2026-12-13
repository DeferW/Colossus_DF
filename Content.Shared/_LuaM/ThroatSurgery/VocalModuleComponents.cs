/*
 * LuaCorp - This file is licensed under AGPLv3
 * Copyright (c) 2026 LuaCorp Contributors
 * See AGPLv3.txt for details.
 */
using Content.Shared._Shitmed.Medical.Surgery.Tools;
using Content.Shared.Corvax.TTS;
using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;

namespace Content.Shared._LuaM.ThroatSurgery;

[RegisterComponent, NetworkedComponent]
public sealed partial class VocalModuleComponent : Component, ISurgeryToolComponent
{
    [DataField]
    public ProtoId<TTSVoicePrototype>? Voice;

    public string ToolName => "a vocal module";
    public bool? Used { get; set; }
    public float Speed { get; set; } = 1f;
}

[RegisterComponent, NetworkedComponent]
public sealed partial class VocalModuleMissingComponent : Component;

[RegisterComponent]
public sealed partial class InstalledVocalModuleComponent : Component
{
    public EntityUid Module;
}
