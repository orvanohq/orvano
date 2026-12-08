using Orvano.Cli;
using Orvano.Cli.Core;

// `orvano --version` prints the product version from Directory.Build.props. The commands and the rules every command
// follows (output, exit codes, files) are spec 0031's; the tree is built in Cli.cs.
return await Cli.RunAsync(args, CliHost.Real(), CancellationToken.None).ConfigureAwait(false);
