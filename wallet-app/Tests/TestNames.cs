// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

global using static TestNames;

/// <summary>The tests run on Windows and on Linux: the programs have different names there.</summary>
static class TestNames
{
    public static readonly string Exe = OperatingSystem.IsWindows() ? ".exe" : "";
}
