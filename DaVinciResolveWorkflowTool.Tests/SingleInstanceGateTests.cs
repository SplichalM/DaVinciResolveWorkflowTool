using DaVinciResolveWorkflowTool.Infrastructure;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public class SingleInstanceGateTests
{
    [TestMethod]
    public async Task SecondInstanceSignalsOwnerAndCannotHoldLeaseUntilOwnerExits()
    {
        var folder = Directory.CreateTempSubdirectory("workflow-instance-test-");
        try
        {
            var requested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var first = SingleInstanceGate.Enter(folder.FullName, () => requested.TrySetResult(true)))
            {
                Assert.IsNotNull(first);
                using var second = SingleInstanceGate.Enter(folder.FullName, () => throw new AssertFailedException("Second instance became owner"));
                Assert.IsNull(second);
                Assert.IsTrue(await requested.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            using var next = SingleInstanceGate.Enter(folder.FullName, () => { });
            Assert.IsNotNull(next);
        }
        finally { folder.Delete(true); }
    }

    [TestMethod]
    public void IndependentDataRootsDoNotBlockEachOther()
    {
        var folder = Directory.CreateTempSubdirectory("workflow-instance-roots-");
        try
        {
            using var first = SingleInstanceGate.Enter(Path.Combine(folder.FullName, "A"), () => { });
            using var second = SingleInstanceGate.Enter(Path.Combine(folder.FullName, "B"), () => { });
            Assert.IsNotNull(first);
            Assert.IsNotNull(second);
        }
        finally { folder.Delete(true); }
    }
}
