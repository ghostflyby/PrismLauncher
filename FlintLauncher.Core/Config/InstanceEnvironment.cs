// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//
// The instance-layer environment: everything an instance's typed settings stack needs —
// the user layer's live read face (the flint.json store's Options monitor), and the
// validation engine plus logger factory the instance-side stores take (docs/VALIDATION.md
// section 4.3). The store records' serializer type infos come from Core's StoreJsonContext
// (docs/reform/LAYERING.md section 6: the stores take their type infos from it).
//
// Threaded from the composition root through InstanceList to every discovered instance, and
// through the InstanceStaging wrapper to the creation/copy/import tasks that build instances
// inside a staging folder.

using FlintLauncher.Core.Validation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlintLauncher.Core.Config;

public sealed record InstanceEnvironment(
    IOptionsMonitor<FlintConfigFile>? UserConfig,
    FlintValidation Validation,
    ILoggerFactory LoggerFactory);
