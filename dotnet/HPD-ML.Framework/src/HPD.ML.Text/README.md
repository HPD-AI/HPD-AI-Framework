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
Console.WriteLine(answer.GetValue<bool>("PredictedLabel") ? "Liked it" : "Did not");
```

```csharp
public partial class ReviewNet(int size) : Module
{
    readonly Embedding meaning = new(size, 16); // 16 learned numbers for each word
    readonly Dense output = new(1);

    public override Tensor Forward(Tensor words)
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

## The word list of a published network

Networks such as BERT come with files that say how they cut a text into pieces. `Tokenize` reads those:

```csharp
var pieces = TextTokenizer.Bert("vocab.txt");
var step = ITransform.Tokenize("Review", pieces);    // the column Words
Console.WriteLine($"Use new Embedding({pieces.Count}, ...)");
```

| For networks like | |
| --- | --- |
| BERT | `TextTokenizer.Bert("vocab.txt")`, and `lowerCase: false` for a "cased" one |
| The first Llamas. T5 cannot be read yet | `TextTokenizer.SentencePiece("tokenizer.model")` |
| GPT-2 | `TextTokenizer.Bpe("vocab.json", "merges.txt")` |

What is in the files is saved in the model, so whoever loads it does not need them. The numbers are those of the published network. `Bert` adds
the marks for the start and the end of a text, and `SentencePiece` the one for the start. Short texts are
still filled up with 0, and in some of these lists 0 is a real piece. Only `Bert` has its filler there.

These are only the word lists. HPD ML cannot load the published networks themselves yet.

For classical learners such as logistic regression, use `TextFeaturize` from `HPD-ML-Transforms` instead.
