// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.

// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Keeps the plugin's own changes to one NFO file apart: the sync writing or deleting it, and the
/// genre rewrite comparing and replacing it. Held for one file operation at a time, so a sync
/// waits at most for the replacement of one file. Writers outside the plugin do not take it:
/// Jellyfin's own NFO saver (in the same process), another program, a person.
/// <para>
/// The lock belongs to the file's folder and file name, not to one lock for all files: the sync
/// writes many NFOs in parallel, and one lock would make those wait for each other. The work
/// passed in must not call this class again; the locks are not reentrant.
/// </para>
/// </summary>
internal static class NfoFileLock
{
    // A fixed set shared by all files, so nothing has to be cleaned up. Two files on the same
    // lock only wait for each other.
    private static readonly SemaphoreSlim[] Locks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>
    /// Runs an asynchronous change to an NFO file while holding its lock.
    /// </summary>
    /// <param name="path">The NFO file.</param>
    /// <param name="change">The change.</param>
    /// <param name="cancellationToken">Cancels the wait for the lock.</param>
    /// <returns>Task representing the async operation.</returns>
    internal static async Task RunAsync(string path, Func<Task> change, CancellationToken cancellationToken)
    {
        var fileLock = LockFor(path);
        await fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await change().ConfigureAwait(false);
        }
        finally
        {
            fileLock.Release();
        }
    }

    /// <summary>
    /// Runs a synchronous change to an NFO file while holding its lock.
    /// </summary>
    /// <param name="path">The NFO file.</param>
    /// <param name="change">The change.</param>
    /// <param name="cancellationToken">Cancels the wait for the lock.</param>
    internal static void Run(string path, Action change, CancellationToken cancellationToken)
    {
        var fileLock = LockFor(path);
        fileLock.Wait(cancellationToken);
        try
        {
            change();
        }
        finally
        {
            fileLock.Release();
        }
    }

    // Only the last folder and the file name, without regard to case: the same file can be reached
    // through library paths written differently, and under another case where the volume ignores it.
    private static SemaphoreSlim LockFor(string path)
    {
        string folder = Path.GetFileName(Path.GetDirectoryName(path)) ?? string.Empty;
        int hash = HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(folder),
            StringComparer.OrdinalIgnoreCase.GetHashCode(Path.GetFileName(path)));
        return Locks[(uint)hash % (uint)Locks.Length];
    }
}
