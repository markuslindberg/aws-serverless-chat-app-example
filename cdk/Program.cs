using Amazon.CDK;
using Cdk;

var app = new App();
var regions = new[] { "eu-north-1", "eu-central-1" };
foreach (var region in regions)
{
    _ = new ChatAppStack(app, region, regions.Single(peer => peer != region));
}

app.Synth();
