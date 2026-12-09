# Third-party notices

OneLLM's own code is licensed `MIT OR Apache-2.0`. Material from other projects that ships with the package, or is used by the tests, is listed here.

## Shipped dependencies

- **OneYaml**, **RecursiveAI.OneImage** and **RecursiveAI.OneAudio**, by Recursive AI, LLC, licensed `MIT OR Apache-2.0`. Referenced as NuGet packages.

- **Microsoft.Extensions.AI.Abstractions**, by Microsoft, licensed MIT. Referenced as a NuGet package by `RecursiveAI.OneLlm.Extensions.AI` only.

Nothing else is copied into the package.

## Test data

- **AWS Signature Version 4 test suite** (`testdata/aws-sigv4/`), Copyright 2019 Amazon.com, Inc. or its affiliates, licensed under the Apache License 2.0 (copy and notice in that directory). Used only as test vectors for the request signer; it is not part of any package.
