# ESPHome native API schema — third-party notice

`api.proto` and `api_options.proto` are copies from ESPHome (https://github.com/esphome/esphome,
`esphome/components/api/`), tag **2026.11.3** — the same release the Device Builder is pinned to in
`docker-compose.yml`. Raise both together.

ESPHome publishes its C/C++ runtime (`.c .cpp .h .hpp .tcc .ino`) under GPLv3 and **all other parts under the
MIT license**; `.proto` files fall under MIT. Only these two schema files are copied; no ESPHome C++ or Python code
is included in Domovoy.

Changes in this copy (everything else is byte-for-byte the upstream file):

1. `option csharp_namespace = "Domovoy.Connectivity.EspHomeApi.Messages";` after the `syntax` line of each file.
2. `message void` is renamed to `VoidMessage` (and the 49 `returns (void)` in `api.proto`): `void` is a C# keyword.

To update: copy both files from the new tag, re-apply the two changes, rebuild and run the `EspHomeApi*` tests.

## MIT License

Copyright (c) 2019 ESPHome

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
