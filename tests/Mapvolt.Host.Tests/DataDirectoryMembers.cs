namespace Mapvolt.Host.Tests;

/// <summary>
/// The member of <see cref="CommandLine"/> for the directory of revisions. It is found by reflection, so that the tests
/// build before the member exists and fail with a clear text instead. As soon as <see cref="CommandLine"/> has it, the
/// compiler takes that one and not the one here.
/// </summary>
internal static class DataDirectoryMembers
{
    extension(CommandLine line)
    {
        /// <summary>The directory as it was given, or the default.</summary>
        public string DataDirectory
        {
            get
            {
                var member = typeof(CommandLine).GetProperty("DataDirectory", typeof(string));
                Assert.True(member is not null, "CommandLine needs the member of the contract: string DataDirectory.");
                return (string)member.GetValue(line)!;
            }
        }
    }
}
