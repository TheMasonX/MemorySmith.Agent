using Agent.Construction;
using Agent.Core;
using Agent.Tools;
using Agent.Planning;
using Agent.Planning.Goals;

namespace MemorySmith.Agent.Tests;

[TestFixture]
public class SmallHouseTests
{
    private static BuildGoal House()
    {
        var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName,"MemorySmith.Agent.slnx")))
            root = root.Parent;
        var file = Path.Combine(root!.FullName,"Data","Pages","blueprints","small-house.md");
        var (metadata,blocks) = BlueprintParser.Parse(File.ReadAllText(file));
        return new BuildGoal(metadata,blocks,new BuildOrigin(97,4,157,BuildOriginSource.Explicit));
    }

    [TestCase("creative")]
    [TestCase("survival")]
    public void HousePlanMatchesRealBlueprintAndWallSupports(string mode)
    {
        var house = House();
        var inventory = house.Blueprint.Materials.ToDictionary(m=>m.Block,m=>m.Quantity);
        var state = new WorldState { GameMode=mode }.With(b=>b.SetInventory(mode=="creative"?new():inventory));
        var plan = new HtnTaskLibrary().DecomposeBuild(house.Blueprint,house.Blocks,house.Origin,state);
        var snapshot = BuildSnapshot.Capture(house,state)!;
        Assert.That(plan.Count,Is.EqualTo(218));
        Assert.That(snapshot.Cells.Count,Is.EqualTo(217));
        Assert.That(snapshot.Cells.Values.Count(v=>v=="wall_torch"),Is.EqualTo(4));
        foreach (var entry in inventory)
            Assert.That(house.Blocks.Count(b=>b.BlockId==entry.Key),Is.EqualTo(entry.Value),entry.Key);
        foreach (var torch in house.Blocks.Where(b=>b.BlockId=="torch"))
        {
            var support = torch.Facing switch {
                "south"=>new Position(97+torch.X,4+torch.Y,156+torch.Z),
                "east"=>new Position(96+torch.X,4+torch.Y,157+torch.Z),
                _=>throw new AssertionException("Missing wall orientation")
            };
            Assert.That(snapshot.Cells[support],Is.EqualTo("oak_planks"));
        }
        Assert.That(house.Blocks.Single(b=>b.BlockId=="red_bed").Facing,Is.EqualTo("south"));
    }

    [Test]
    public void SurveyUsesExecutionOrderAndPreservesMissingCells()
    {
        var snapshot = BuildSnapshot.Capture(House(),new WorldState())!;
        var scan = new BlocksQueriedEvent([new(98,4,157,"cobblestone",1),
            new(97,4,157,"air",0),new(105,4,163,"cobblestone",1)],snapshot.From,snapshot.To,null,DateTimeOffset.UtcNow);
        Assert.That(snapshot.ConfirmedIndices(scan), Is.EqualTo(new[]{1,62}));
    }

    [Test]
    public void ChatDoesNotDiscardPendingPlacement()
    {
        var q = new ActionQueue();
        var place = ActionFactory.Create("place");
        var chat = ActionFactory.Create("Chat");
        q.EnqueueAll([place,chat,ActionFactory.Create("GetStatus")]);
        Assert.That(q.DequeueChat(),Is.SameAs(chat));
        Assert.That(q.DequeueChat(),Is.Null);
        Assert.That(q.Dequeue(),Is.SameAs(place));
        Assert.That(q.Dequeue()?.Tool,Is.EqualTo("GetStatus"));
    }

    [Test]
    public void PlacementSchemaDeclaresFacing()
    {
        var schema = new PlaceBlockTool(null!).InputSchema;
        Assert.That(schema.GetProperty("properties").TryGetProperty("facing",out _),Is.True);
    }

    [Test]
    public void BuildAcceptsMisfiledModelIdentifierWithoutReparsingPlayerText()
    {
        var intent = new IntentDraft("yes","build","small-house",null,null,97,4,157,1,null,"");
        var request = new IntentManager().BuildGoalRequest(intent) as BuildGoalRequest;
        Assert.That(request?.Blueprint,Is.EqualTo("small-house"));
        Assert.That(request?.Origin?.X,Is.EqualTo(97));
    }

    [Test]
    public async Task InvalidStepRejectsWholeSequence()
    {
        var factory = new GoalFactory(itemRegistry:null,blueprintRepository:null);
        Assert.That(await ChatGoalAdmission.ResolveAsync(factory,new NightRequest(),["unsupported step"],default),Is.Null);
        Assert.That(await ChatGoalAdmission.ResolveAsync(factory,new BuildGoalRequest("unknown"),null,default),Is.Null);
    }
}
