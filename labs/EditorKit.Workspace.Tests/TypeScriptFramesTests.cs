using EditorKit.JavaScript;

namespace EditorKit.Workspace.Tests;

public sealed class TypeScriptFramesTests
{
    [Fact]
    public async Task Cancelling_a_partial_transfer_requires_a_new_child_and_complete_sync()
    {
        var root = Directory.CreateTempSubdirectory("editor-frames-");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var stage = Path.Combine(root.FullName, "stage");
            _ = TypeScriptRuntime.CreateProvider();
            using var worker = new TypeScriptWorker(() =>
            {
                var node = Path.Combine(AppContext.BaseDirectory, "EditorKit-TypeScript",
                    OperatingSystem.IsWindows() ? "node.exe" : "node");
                var start = TypeScriptWorker.StartInfo(node, stage, """
                    const fs = require("node:fs");
                    const stage = process.argv[1];
                    let count = 0;
                    require("node:readline").createInterface({input:process.stdin}).on("line", line => {
                      if (line === "start") return console.log("true");
                      if (line !== "part") return console.log(count);
                      count++;
                      fs.writeFileSync(stage, "");
                      const wait = setInterval(() => {
                        if (fs.existsSync(stage)) return;
                        clearInterval(wait);
                        console.log("true");
                      },10);
                    });
                    """);
                return (start, "start"u8.ToArray());
            });
            var stamp = new object();
            var pending = worker.SendFramesAsync(stamp, _ => ["part"u8.ToArray(), "commit"u8.ToArray()], cancel.Token);
            while (!File.Exists(stage)) await Task.Delay(10, timeout.Token);
            cancel.Cancel();
            File.Delete(stage);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            var result = await worker.SendFramesAsync(stamp, previous =>
            {
                Assert.Null(previous);
                return ["count"u8.ToArray()];
            }, timeout.Token);
            Assert.Equal(0, result.GetInt32());
            await worker.SendFramesAsync(stamp, previous =>
            {
                Assert.Same(stamp, previous);
                return ["count"u8.ToArray()];
            }, timeout.Token);
        }
        finally { root.Delete(true); }
    }
}
