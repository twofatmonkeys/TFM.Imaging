using BenchmarkDotNet.Running;

// Run: dotnet run -c Release --project benchmarks/TFM.Imaging.Benchmarks -- --filter '*'
// See benchmarks/README.md for the corpus, the filters and how the report is produced.
BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
