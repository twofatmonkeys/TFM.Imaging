```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.22631.6199/23H2/2023Update/SunValley3)
Intel Xeon Gold 6138 CPU 2.00GHz, 1 CPU, 20 logical and 20 physical cores
.NET SDK 11.0.101
  [Host]     : .NET 10.0.16 (10.0.16, 10.0.1626.57010), X64 RyuJIT x86-64-v4
  Job-DRYOBN : .NET 10.0.16 (10.0.16, 10.0.1626.57010), X64 RyuJIT x86-64-v4

IterationCount=12  LaunchCount=1  WarmupCount=6  

```
| Method                            | File                   | Mean       | Error       | StdDev      | Ratio | RatioSD | Gen0    | Gen1    | Gen2    | Allocated | Alloc Ratio |
|---------------------------------- |----------------------- |-----------:|------------:|------------:|------:|--------:|--------:|--------:|--------:|----------:|------------:|
| **MetadataExtractor_Read**            | **M/photo_lossy_q80.webp** | **278.321 μs** |  **51.4997 μs** |  **37.2377 μs** |  **1.01** |    **0.17** | **21.4844** |  **1.9531** |       **-** | **191.37 KB** |        **1.00** |
| TfmImaging_Read                   | M/photo_lossy_q80.webp |  14.113 μs |   0.2787 μs |   0.2015 μs |  0.05 |    0.01 |  3.0212 |  0.1678 |       - |  24.78 KB |        0.13 |
| MetadataExtractor_ReadAndDescribe | M/photo_lossy_q80.webp | 424.788 μs |  55.1589 μs |  39.8835 μs |  1.55 |    0.22 | 25.3906 |  1.9531 |       - | 214.28 KB |        1.12 |
| TfmImaging_ReadAndDescribe        | M/photo_lossy_q80.webp | 103.280 μs |   2.0834 μs |   1.6266 μs |  0.38 |    0.04 |  6.8359 |       - |       - |  62.78 KB |        0.33 |
| MetadataExtractor_Position        | M/photo_lossy_q80.webp | 285.853 μs |  29.7091 μs |  19.6507 μs |  1.04 |    0.14 | 23.4375 |  1.9531 |       - | 191.52 KB |        1.00 |
| TfmImaging_Position               | M/photo_lossy_q80.webp |   5.334 μs |   0.0881 μs |   0.0583 μs |  0.02 |    0.00 |  0.4044 |       - |       - |   3.33 KB |        0.02 |
| TfmImaging_Strip                  | M/photo_lossy_q80.webp |   8.229 μs |   0.2533 μs |   0.1507 μs |  0.03 |    0.00 |  5.0659 |       - |       - |  41.55 KB |        0.22 |
| TfmImaging_StripPosition          | M/photo_lossy_q80.webp | 112.180 μs |   2.5762 μs |   2.0113 μs |  0.41 |    0.05 | 17.0898 |  1.0986 |       - | 140.66 KB |        0.73 |
|                                   |                        |            |             |             |       |         |         |         |         |           |             |
| **MetadataExtractor_Read**            | **M/real_lake.jpg**        | **313.057 μs** |  **43.3741 μs** |  **33.8637 μs** |  **1.01** |    **0.15** | **19.5313** |  **3.9063** |       **-** |  **168.4 KB** |        **1.00** |
| TfmImaging_Read                   | M/real_lake.jpg        |  18.497 μs |   0.8064 μs |   0.6296 μs |  0.06 |    0.01 |  3.5095 |  0.1831 |       - |  28.89 KB |        0.17 |
| MetadataExtractor_ReadAndDescribe | M/real_lake.jpg        | 489.312 μs |  56.1774 μs |  43.8596 μs |  1.58 |    0.21 | 23.4375 |  3.9063 |       - | 193.48 KB |        1.15 |
| TfmImaging_ReadAndDescribe        | M/real_lake.jpg        | 107.260 μs |   1.0372 μs |   0.8097 μs |  0.35 |    0.04 |  8.1787 |  0.7324 |       - |  66.89 KB |        0.40 |
| MetadataExtractor_Position        | M/real_lake.jpg        | 315.257 μs |  30.7456 μs |  24.0041 μs |  1.02 |    0.13 | 19.5313 |  1.9531 |       - | 168.54 KB |        1.00 |
| TfmImaging_Position               | M/real_lake.jpg        |   5.491 μs |   0.0886 μs |   0.0692 μs |  0.02 |    0.00 |  0.4044 |       - |       - |   3.33 KB |        0.02 |
| TfmImaging_Strip                  | M/real_lake.jpg        | 145.853 μs |   9.7498 μs |   7.0497 μs |  0.47 |    0.05 | 36.8652 | 36.8652 | 36.8652 | 116.63 KB |        0.69 |
| TfmImaging_StripPosition          | M/real_lake.jpg        | 300.537 μs |   9.2166 μs |   7.1957 μs |  0.97 |    0.10 | 41.5039 | 41.5039 | 41.5039 | 215.52 KB |        1.28 |
|                                   |                        |            |             |             |       |         |         |         |         |           |             |
| **MetadataExtractor_Read**            | **M/real_lake.png**        | **324.573 μs** |  **25.7548 μs** |  **17.0352 μs** |  **1.00** |    **0.07** | **19.5313** |  **1.9531** |       **-** | **167.41 KB** |        **1.00** |
| TfmImaging_Read                   | M/real_lake.png        |  44.806 μs |   1.0919 μs |   0.8525 μs |  0.14 |    0.01 |  3.6621 |  0.2441 |       - |  30.34 KB |        0.18 |
| MetadataExtractor_ReadAndDescribe | M/real_lake.png        | 692.238 μs | 237.2693 μs | 171.5612 μs |  2.14 |    0.52 | 23.4375 |  3.9063 |       - | 191.59 KB |        1.14 |
| TfmImaging_ReadAndDescribe        | M/real_lake.png        | 157.617 μs |   5.5662 μs |   4.3457 μs |  0.49 |    0.03 |  8.3008 |  0.9766 |       - |  68.34 KB |        0.41 |
| MetadataExtractor_Position        | M/real_lake.png        | 337.273 μs |  33.0736 μs |  21.8761 μs |  1.04 |    0.08 | 19.5313 |  1.9531 |       - | 167.54 KB |        1.00 |
| TfmImaging_Position               | M/real_lake.png        |   5.918 μs |   0.0320 μs |   0.0249 μs |  0.02 |    0.00 |  0.4044 |       - |       - |   3.33 KB |        0.02 |
| TfmImaging_Strip                  | M/real_lake.png        | 486.125 μs |  62.7471 μs |  48.9888 μs |  1.50 |    0.16 | 88.8672 | 88.8672 | 88.8672 | 982.63 KB |        5.87 |
| TfmImaging_StripPosition          | M/real_lake.png        | 885.878 μs |  57.1955 μs |  44.6545 μs |  2.74 |    0.19 | 97.6563 | 87.8906 | 87.8906 | 1081.2 KB |        6.46 |
