using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.NeuralNetworks.Tests;
using HPD.ML.Serialization.Zip;

// Writes what the model file args[0] predicts for the made data args[1], as exact bits.
var model = IModel.Load(args[0]);
var data = args[1] switch
{
    "customers" => Made.Customers(40, seed: 9),
    "photos" => Made.Photos(20, seed: 9),
    "reviews" => Made.Reviews(40, seed: 9),
    _ => throw new ArgumentException($"There is no made data '{args[1]}'.")
};
Console.WriteLine(Made.Bits(model.Apply(data)));
