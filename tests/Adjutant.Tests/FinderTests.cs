namespace Adjutant.Tests;

public class FinderTests
{
    /// <summary>What an agent types into find_action, and what has to be among the first three, which come with their arguments.</summary>
    [Theory]
    [InlineData("backup a database", "backup.run")]
    [InlineData("restore backup", "backup.restore")]
    [InlineData("keep more backups", "backup.policy")]
    [InlineData("add a server", "node.join", "node.provision")]
    [InlineData("order a hetzner vps", "node.provision")]
    [InlineData("schedule a cron job", "job.set")]
    [InlineData("run something every night", "job.set", "backup.policy")]
    [InlineData("set environment variable", "service.update")]
    [InlineData("increase memory limit", "service.update")]
    [InlineData("https certificate", "domain.add")]
    [InlineData("redirect www", "domain.add")]
    [InlineData("password protect", "domain.add")]
    [InlineData("rate limit", "domain.add")]
    [InlineData("run a command in a container", "service.exec")]
    [InlineData("open a shell", "service.exec")]
    [InlineData("roll back", "service.rollback")]
    [InlineData("undo the last release", "service.rollback")]
    [InlineData("preview pull request", "service.update", "service.create")]
    [InlineData("who changed this", "activity.list")]
    [InlineData("audit log", "activity.list")]
    [InlineData("delete service", "service.delete")]
    [InlineData("alert to slack", "channel.add")]
    [InlineData("notifications", "channel.add")]
    [InlineData("scale to two replicas", "service.scale")]
    [InlineData("move to another server", "service.move")]
    [InlineData("take a server out for maintenance", "node.drain")]
    [InlineData("clean up disk", "node.prune")]
    [InlineData("free disk space", "node.prune")]
    [InlineData("upload files", "service.create", "service.deploy")]
    [InlineData("private docker registry", "registry.set")]
    [InlineData("s3 bucket", "storage.set")]
    [InlineData("connection string", "database.url")]
    [InlineData("what does it cost", "cost.report")]
    [InlineData("save money", "advice.list", "cost.report")]
    [InlineData("access logs", "service.traffic")]
    [InlineData("why did the build fail", "deployment.log")]
    [InlineData("docker-compose", "compose.deploy")]
    [InlineData("store an api key", "secret.set")]
    [InlineData("export project to git", "manifest.export")]
    [InlineData("wake up", "service.start")]
    [InlineData("install wordpress", "template.search")]
    [InlineData("cron", "job.set")]
    [InlineData("node", "node.list", "node.get", "node.join", "node.drain", "node.prune")]
    public async Task Plain_words_lead_to_the_right_action(string query, params string[] any)
    {
        await using var f = new TestFleet();
        var top = f.C.Actions.Search(query).Take(3).Select(a => a.Name).ToList();
        Assert.True(top.Intersect(any).Any(), $"'{query}' found {string.Join(", ", top)}");
    }

    [Fact]
    public async Task Words_that_mean_nothing_find_nothing()
    {
        await using var f = new TestFleet();
        Assert.Empty(f.C.Actions.Search("the to of"));
        Assert.Empty(f.C.Actions.Search("quantum banana"));
        Assert.True(f.C.Actions.Search("").Count() > 60);
    }
}
