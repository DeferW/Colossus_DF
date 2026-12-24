/*
 * Monolith-DS - This file is licensed under AGPLv3
 * Copyright (c) 2026 Monolith-DS Contributors
 * See AGPLv3.txt for details.
 */
using Content.Server.Administration;
using Content.Shared.Administration;
using Robust.Shared.Console;

namespace Content.Server._LuaM.Contracts;

[AdminCommand(AdminFlags.Admin)]
public sealed partial class ContractTestCommand : IConsoleCommand
{
    [Dependency] private IEntityManager _entities = default!;

    public string Command => "contracttest";
    public string Description => "Управляет проверками онлайна и присутствия ММС в контрактах до конца раунда.";
    public string Help => "contracttest [on|off]";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var system = _entities.System<SupplyContractSystem>();
        if (args.Length == 1 && args[0] is "on" or "off")
            system.SetPopulationOverride(args[0] == "on");
        else if (args.Length != 0)
        {
            shell.WriteError(Help);
            return;
        }

        shell.WriteLine(system.IgnorePopulation
            ? "Проверки онлайна и ММС отключены. Обновите список заказов."
            : "Проверки онлайна и ММС включены.");
    }
}
