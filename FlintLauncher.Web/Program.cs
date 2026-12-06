// SPDX-License-Identifier: GPL-3.0-only
// SPDX-FileCopyrightText: 2026 FlintLauncher Contributors
//

using WebHostBuilder = FlintLauncher.Web.WebHostBuilder;

(await WebHostBuilder.BuildWebApplicationAsync(args)).Run();

// Exposed for WebApplicationFactory-based integration tests.
namespace FlintLauncher.Web
{
    public class Program;
}
