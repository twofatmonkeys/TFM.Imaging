using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;

// Run: dotnet run -c Release --project benchmarks/TFM.Imaging.Benchmarks -- --filter '*' --job short
// See benchmarks/README.md for the corpus, the filters and how the report is produced.
// Corpus file names run to about 30 characters; the default column width would truncate them.
var config = DefaultConfig.Instance.WithSummaryStyle(SummaryStyle.Default.WithMaxParameterColumnWidth(40));
BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
