# HPD-ML-NeuralNetworks-Mlx

An engine for HPD ML that runs on Apple's MLX, for the graphics processor of a Mac with Apple silicon.

**Speed on a real Mac has not been measured.** Nothing says that it is faster than the built-in engine. The suite that
every engine must pass is run on the graphics processor of GitHub's virtual Macs, and on the CPU with MLX for Linux. It
has not run on a physical Mac.

## Turning it on

Reference the package. No code is needed: every step and prediction then runs on this engine. If it cannot run, the first
step or prediction fails and says why. It never goes back to the built-in engine by itself.

The package has MLX in it, for `osx-arm64` and macOS 14 or newer: libmlx and its Metal library as Apple publishes them,
and MLX's C interface, built from source. Their licences are in `licenses/mlx`. Nothing else needs to be installed.

On other systems the package has no library. `HPD_ML_MLX` names MLX's C interface (libmlxc), or its folder; without a
graphics processor it then runs on the CPU. This is how the tests run it on Linux, and is of no other use.

## What is different from the built-in engine

- Results are close, not the same to the last bit.
- A graphics processor takes numbers below the smallest normal float (about 1.2e-38) for 0.
- MLX has no loop in a compiled function. So a `While` is run from .NET, round by round, and the computer waits for the
  graphics processor after each round, to know whether to go on.
- Every shape of a step is built once for itself. A program with many batch sizes builds many times.
- Compiled steps are not kept on disk. Each start of a program builds them again.
- All calls into MLX are made on one thread of its own, and callers take turns.
- `AddAt`, which the gradient of a table lookup uses, is added up on the CPU, so that it gives the same bits every time.
- Random numbers are the same as the built-in engine's. They are drawn on the CPU and handed over in every step.
- A number that is not a line of its table is found after the step has run, not at once. Nothing of such a step is kept.
- Weights are floats only. A ternary weight is stored as 2 bits a number and is in MLX as floats.
- `Print`, waiting optimizer rows and the checks of gradients read numbers back in every step.
- An application that references this package and the PJRT package does not build. The MKL package can be beside it,
  and does nothing then.
