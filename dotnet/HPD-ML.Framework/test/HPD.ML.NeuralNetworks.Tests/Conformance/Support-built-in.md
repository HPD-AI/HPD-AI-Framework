# What the built-in engine supports

Written by `RecordedTests` from what the engine did with every case in `Cases.cs`. Do not edit it by hand.

## Its kernels

The first of them that accepts an operation is taken.

| Kernel | Operations | Element types |
|---|---|---|
| user | User | Float32 |
| ternary bytes | ByteMatMul | Float32, Ternary |
| small weights | MatMul, MatMulTransposed | Float32, Int8, Int4 |
| float panels | MatMul, Conv, ConvInput | Float32 |
| float filter gradient | ConvWeight | Float32 |
| pooling | MaxPool, MaxPoolBack | Float32 |
| plain | all, and it says what they mean | Float32, Ternary |

## Its operations

| Operation | Computes | Gradient |
|---|---|---|
| Fill | yes | yes |
| Constant | yes | yes |
| Add | yes | yes |
| Subtract | yes | yes |
| Multiply | yes | yes |
| Divide | yes | yes |
| Scale | yes | yes |
| Exp | yes | yes |
| Log | yes | yes |
| Sqrt | yes | yes |
| Sigmoid | yes | yes |
| Tanh | yes | yes |
| Relu | yes | yes |
| IsPositive | yes | none |
| Cos | yes | yes |
| Sum | yes | yes |
| Max | yes | yes |
| Broadcast | yes | yes |
| Reshape | yes | yes |
| Permute | yes | yes |
| Slice | yes | yes |
| Pad | yes | yes |
| MatMul | yes | yes |
| Conv | yes | yes |
| ConvInput | yes | yes |
| ConvWeight | yes | yes |
| MaxPool | yes | yes |
| MaxPoolBack | yes | yes |
| Take | yes | yes |
| AddAt | yes | yes |
| Select | yes | yes |
| While | yes | yes |
| Put | yes | yes |
| FirstAt | yes | none |
| Round | yes | none |
| ByteMatMul | yes | none |
| Sin | yes | yes |
| Power | yes | yes |
| IsEqual | yes | none |
| Order | yes | none |
| Attend | yes | yes |
| MatMulTransposed | yes | yes |
| CumSum | yes | yes |
| Widen | yes | yes |
| ClassLoss | yes | yes |
| ClassLossBack | yes | yes |
