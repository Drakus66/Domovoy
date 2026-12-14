// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2025-2026 Ilya Dryagin
// This file is part of Domovoy, licensed under AGPL-3.0-or-later. See LICENSE.

using Domovoy.Access;

namespace Domovoy.AssistantService.Tools.Control;

/// <summary>Refusals worded for the person behind the client.</summary>
public static class Denials
{
    public static string Explain(string? denial, string? zoneName = null) => denial switch
    {
        AccessDenial.ReadOnly => "это подключение только для чтения",
        AccessDenial.Never => "это не выполняется никому — безопасный минимум дома не отключается",
        AccessDenial.Zone => zoneName is null
            ? "в этой зоне вам управлять нельзя"
            : $"в зоне «{zoneName}» вам управлять нельзя",
        AccessDenial.OwnerOnly => "это может только хозяин",
        AccessDenial.RiskAboveDoor => "этому подключению такое не разрешено — хозяин может расширить права токена в настройках",
        AccessDenial.Permission => "у вас нет на это разрешения",
        AccessDenial.Guest => "гостю это недоступно",
        _ => "нельзя",
    };
}
