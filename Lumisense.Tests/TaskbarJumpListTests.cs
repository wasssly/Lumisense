using System.Windows.Shell;
using Xunit;

namespace Lumisense.Tests;

public sealed class TaskbarJumpListTests
{
    [Fact]
    public void CreateJumpList_PreservesLabelsOrderAndLaunchArguments() => StaThread.Run(() =>
    {
        const string exe = @"C:\Program Files\Lumisense\Lumisense.exe";
        var list = MainWindow.CreateTaskbarJumpList(exe,
            [(TaskbarActions.Next, "Следующий трек"), (TaskbarActions.Library, "Library")]);

        var tasks = list.JumpItems.Cast<JumpTask>().ToArray();
        Assert.Equal(["Следующий трек", "Library"], tasks.Select(task => task.Title));
        Assert.Equal([TaskbarActions.Next, TaskbarActions.Library],
            tasks.Select(task => TaskbarActions.ParseArgument([task.Arguments])));
        Assert.All(tasks, task =>
        {
            Assert.Equal(exe, task.ApplicationPath);
            Assert.Equal(exe, task.IconResourcePath);
            Assert.Equal(AppContext.BaseDirectory, task.WorkingDirectory);
        });
    });

    [Fact]
    public void CreateJumpList_NoActions_DoesNotExposeRecentFiles() => StaThread.Run(() =>
    {
        var list = MainWindow.CreateTaskbarJumpList("Lumisense.exe", []);

        Assert.Empty(list.JumpItems);
        Assert.False(list.ShowRecentCategory);
        Assert.False(list.ShowFrequentCategory);
    });
}
