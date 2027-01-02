# HPD-ML-Text

Texts as an ordinary column, for the neural networks of HPD ML.

```bash
dotnet add package HPD-ML-Text
dotnet add package HPD-ML-NeuralNetworks
dotnet add package HPD-ML-DataSources        # reads files
dotnet add package HPD-ML-Serialization-Zip  # saves models
```

## From a table to a model

A network reads numbers, so every word gets one. Say that `reviews.csv` starts like this:

```text
Review,Liked
What a lovely film!,true
Two hours of my life that I will not get back,false
```

```csharp
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.DataSources;
using HPD.ML.NeuralNetworks;
using HPD.ML.Serialization.Zip;
using HPD.ML.Text;
using static HPD.ML.NeuralNetworks.Tensor;

var reviews = IDataHandle.LoadCsv("reviews.csv");
var (train, check) = reviews.Split(0.2, seed: 1);
int size = 10_000; // how many different words the network knows

var model = (ILearner.Words("Review", max: size)      // the column Words
    | ILearner.NeuralNetwork("Liked", () => new ReviewNet(size), features: ["Words"]))
    .Fit(train, validation: check);

model.Save("reviews.hpdml");
var answer = IModel.Load("reviews.hpdml").PredictOne(("Review", "A lovely evening"));
Console.WriteLine(answer.Get<bool>("PredictedLabel") ? "Liked it" : "Did not");
```

```csharp
public partial class ReviewNet(int size) : Module
{
    readonly Embedding meaning = new(size, 16); // 16 learned numbers for each word
    readonly Dense output = new(1);

    protected override Tensor Compute(Tensor words)
    {
        var real = Reshape(words > 0f, words.Shape[0], words.Shape[1], 1); // 1 for a word, and 0 where a short text was filled up
        var average = Sum(Meaning(words) * real, 1) / (Sum(real, 1) + 0.001f);
        return average | Flatten | output;
    }
}
```

This network takes the average of the words, so it does not see their order. That is often enough to tell what a text is about.

## What `Words` does

- It learns the words from the training rows, and the list is saved in the model.
- `max` is the number to give to `Embedding`. Two numbers have a meaning of their own: **0** fills up short texts, because the texts of a batch must
  be equally long, and **1** is a word that is not in the list. The others go to the most frequent words. If there are fewer words than that,
  all of them are in the list, also those that occur once.
- A word is letters and digits, in small letters, with an apostrophe inside it as in `don't`. Everything else only separates words.
- With the .NET setting `InvariantGlobalization`, texts with some accents give an error, because .NET cannot read them properly then.
- An empty text, or one that is missing, is an empty list.
- Languages that put no spaces between words, such as Chinese and Japanese, do not work well: a whole sentence becomes one word.

The longest text decides how much work a batch is. Cut very long texts off first.

## Writing text

A network that writes, such as `Gpt2`, is given a text and answers bit by bit:

```csharp
var cuts = Tokenizer.HuggingFace("gpt2/tokenizer.json");
var network = Gpt2.FromFolder("gpt2", WeightFormat.Int8);    // or Int4 for less memory, or leave it out for floats

var options = new GenerationOptions { Temperature = 0.8f, TopP = 0.9f, MaxNewTokens = 200 };
foreach (string part in network.Write("Once upon a time", cuts, options, stop: ["\n\n"]))
    Console.Write(part);
```

How many bits the weights have is chosen once, when the network is loaded (or later with `network.Shrink`, and it is kept when
you save it). `Write`, `Generator` and `Step` all follow it.

The text ends before the first of the `stop` strings. To end at a marker, give its number to `GenerationOptions.EndTokens`.

## The pieces of a published network

Published networks come with files that say how they cut a text into pieces. `Tokenizer` reads them:

```csharp
var tokens = Tokenizer.Gpt2("vocab.json", "merges.txt");
int[] ids = tokens.Encode("Hello there");
string back = tokens.Decode(ids);

var step = ITransform.Tokenize("Review", tokens);    // the column Words
Console.WriteLine($"Use new Embedding({tokens.Count}, ...)");
```

| For networks like | |
| --- | --- |
| GPT-2 | `Tokenizer.Gpt2("vocab.json", "merges.txt")` |
| OpenAI's later ones, Llama 3 | `Tokenizer.Tiktoken("name.tiktoken", Split.Cl100k)`, with the split and the markers of the network |
| Any with a byte-level BPE `tokenizer.json` | `Tokenizer.HuggingFace("tokenizer.json")` |
| BERT | `Tokenizer.Bert("vocab.txt")`, and `lowerCase: false` for a "cased" one |
| The first Llamas. T5 cannot be read yet | `Tokenizer.SentencePiece("tokenizer.model")` |

A network that writes gives one number at a time. `Writer` turns them into text, and holds back half a character:

```csharp
var writing = tokens.Writer();
foreach (int id in ids)
    Console.Write(writing.Add(id));  // for each number
Console.Write(writing.Finish());     // at the end
```

With byte pair encoding, a marker such as `<|endoftext|>` that a user types is ordinary text. `tokens.Marker("<|endoftext|>")` gives
its number. BERT and SentencePiece do what Microsoft.ML.Tokenizers does with such text.

What is in the files is saved in the model, so whoever loads it does not need them. The numbers are those of the published network. `Bert` adds
the marks for the start and the end of a text, and `SentencePiece` the one for the start. Short texts are
still filled up with 0, and in some of these lists 0 is a real piece. Only `Bert` has its filler there.

These are only the pieces. HPD ML cannot load the published networks themselves yet.

## Learning pieces from your own texts

A network that you train from nothing can have its own pieces, learned from the kind of text it will read:

```csharp
IEnumerable<string> texts = File.ReadLines("corpus.txt");    // read a part at a time, so it may be larger than memory
var learned = Tokenizer.Train(texts, new TokenizerOptions
{
    Size = 32_000,                                  // the number to give to Embedding
    Markers = ["<|pad|>", "<|user|>", "<|end|>"],   // numbers 0, 1, 2
    PhraseTokens = 8_000,                           // of Size: pieces that can span words; 0 for none
});
```

This is byte pair encoding: any text can be read and written back. The same texts give the same tokenizer, on any number of
cores and in any order. It is saved in the model like any other.

A `TokenizerTrainer` can be stopped, saved, gone on with and grown, with the same result as one run:

```csharp
var trainer = new TokenizerTrainer(new TokenizerOptions { Size = 32_000 });
trainer.Add(texts);
var stop = new CancellationTokenSource();           // stop.Cancel(), for example on Ctrl+C, ends the training
try
{
    trainer.Train(cancellationToken: stop.Token);
}
catch (OperationCanceledException)
{
}
trainer.Save("tokenizer.training");                 // the merges done so far are kept

var later = TokenizerTrainer.Load("tokenizer.training");
var resumed = later.Train();
var larger = later.Train(64_000, phraseTokens: 0);  // keeps every number of the smaller one
```

The saved file holds every different piece of the texts, so treat it as you treat the texts. Without phrase tokens the trainer
needs memory for the different pieces only. With them it keeps the order of all pieces as well, and needs about 15 times the
size of the texts at its busiest (0.8 GB was measured for 50 MB).

For classical learners such as logistic regression, use `TextFeaturize` from `HPD-ML-Transforms` instead.
