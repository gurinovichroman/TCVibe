using System.Runtime.CompilerServices;
using System.Windows.Threading;
using FluentAssertions;
using TCV.App.Controls;
using TCV.App.ViewModels;
using TCV.Core.Domain;

namespace TCV.App.Tests;

/// <summary>The in-place name box lives in every row; the entry it shows outlives the row.</summary>
public class NameEditBoxTests
{
    [Fact]
    public async Task NameEditBox_RowThrownAway_IsNotHeldByItsEntry()
    {
        var fs = new InMemoryFileSystem("file");
        fs.AddFile("/C:/work/notes.txt", [1]);
        var entry = new FileEntryViewModel((await fs.GetEntryAsync(new VfsPath("/C:/work/notes.txt")))!);

        var alive = true;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var box = AttachBox(entry);

                // The box's bindings finish attaching on the dispatcher; until they do, the binding
                // engine holds the box itself.
                var dispatcher = Dispatcher.CurrentDispatcher;
                dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                for (var i = 0; i < 3 && box.IsAlive; i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                }

                alive = box.IsAlive;
                dispatcher.InvokeShutdown();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        failure.Should().BeNull();
        // A refresh keeps the entry of an unchanged file and drops the grid's row: the row's box must go
        // with it, or every refresh leaks one row per kept entry.
        alive.Should().BeFalse();
        GC.KeepAlive(entry);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference AttachBox(FileEntryViewModel entry) =>
        new(new NameEditBox { DataContext = entry });
}
