# Vendored WebGL Assets for RookVision 3D Inspector

All scripts in this directory are loaded strictly offline inside WebView2 from `https://app.rook.invalid/vendor/...` under `script-src 'self'`. Zero runtime CDN or network requests are made.

## Included Bundle

- **`rook-three-bundle.min.js`** (`812,190` bytes)
  - **Source package:** `three@0.170.0` (MIT License, https://threejs.org/)
  - **Included modules:**
    - `three` core WebGL renderer, math, materials, scene graph (`THREE`)
    - `three/examples/jsm/controls/OrbitControls.js`
    - `three/examples/jsm/loaders/GLTFLoader.js`
    - `three/examples/jsm/loaders/FBXLoader.js` (includes bundled `fflate@0.8.2` zlib decompression for compressed binary FBX files)
    - `three/examples/jsm/loaders/OBJLoader.js`
    - `three/examples/jsm/loaders/MTLLoader.js`
  - **Bundler:** `esbuild@0.24.2` (`--bundle --minify --format=iife --target=es2020`, zero bare ESM `import`/`export` statements)
  - **SHA-256:** `450FDB16A577B28F36D0393E7BB332BC976B4AE879DCCCA18260A88141EF713D`

## Upstream License Texts

### Three.js (`three@0.170.0`)

```text
The MIT License

Copyright © 2010-2024 three.js authors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
THE SOFTWARE.
```

### fflate (`0.8.2`, bundled in `three/examples/jsm/libs/fflate.module.js`)

```text
MIT License

Copyright (c) 2023 Arjun Barrett

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in
all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
THE SOFTWARE.
```
