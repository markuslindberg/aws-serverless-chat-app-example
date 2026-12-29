using Amazon.CDK;
using Cdk;

var app = new App();
var alarmTopic = app.Node.TryGetContext("alarmTopicName") switch
{
    null => null,
    string name when name.Length is > 0 and <= 256
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') => name,
    _ => throw new ArgumentException("alarmTopicName must be the name of a standard SNS topic in both regions")
};
var regions = new[] { "eu-north-1", "eu-central-1" };
foreach (var region in regions)
{
    _ = new ChatAppStack(app, region, regions.Single(peer => peer != region), alarmTopic);
}

app.Synth();
