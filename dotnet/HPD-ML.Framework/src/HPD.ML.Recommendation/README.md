# HPD-ML-Recommendation

"People who liked this also liked": learns from what people rated, bought or watched, and says what else suits each of
them. You need a table that says who and what, and perhaps how much. You need to know nothing about the people or the
items themselves.

## Install

```bash
dotnet add package HPD-ML-Recommendation
```

## If people gave ratings

```csharp
var ratings = Table.From(
    ("User", new[] { "Anna", "Anna", "Anna", "Anna", "Ben", "Ben", "Ben", "Ben", "Cleo", "Cleo", "Dan", "Dan" }),
    ("Movie", new[] { "Alien", "Dune", "Matrix", "Titanic", "Alien", "Dune", "Titanic", "Notebook", "Titanic", "Notebook", "Alien", "Dune" }),
    ("Stars", new[] { 5f, 5f, 5f, 1f, 1f, 2f, 5f, 5f, 5f, 4f, 4f, 5f }));

var model = ILearner.MatrixFactorization("User", "Movie", "Stars").Fit(ratings);

var best = model.Recommend("Dan", count: 10);          // items with scores, best first
var alike = model.Similar("Alien", count: 10);         // items like this one
float stars = model.PredictOne(("User", "Dan"), ("Movie", "Titanic")).Get<float>("Score"); // the stars that Dan would give
```

Dan and Anna agree about two films, so the best for Dan is "Matrix", which Anna likes.

Users and items are text or whole numbers, as they are in your data. A table like this one is too small to learn much
from. A few thousand ratings, and several for each user and item, are a start.

## If people only bought, clicked or watched

```csharp
var model = ILearner.ImplicitMatrixFactorization("User", "Product").Fit(purchases);
```

Each row says that someone chose something. Rows with the same user and product add up. If you have a column that says
how often or how long, name it too: `ILearner.ImplicitMatrixFactorization("User", "Song", "Minutes")`. Its unit does not
matter.

Do not use this for ratings: a bad rating would count as a choice. And do not use the first one for purchases: if all
ratings are 1, there is nothing to learn.

## What you get

`Recommend` and `Similar` work on the model, also if it is a pipeline or was loaded from a file.

- `Recommend(user, count)` leaves out what the user already has in the training data. `includeSeen: true` keeps it.
- `Similar(item, count)` finds items that go to the same people. The score goes from 1, the same taste, to -1.
- Both may be called by several threads at once.

`Apply` adds two columns to a table with users and items:

| Column | Meaning |
| --- | --- |
| `Score` | For ratings, the rating that the user would give. Without ratings, near 1 if the item suits the user and near 0 if not. |
| `Known` | False if the user or the item was not in the training data. |

A predicted rating can be a little above the highest or below the lowest one. It is not cut off, because that would make
the best items equal. Use `Math.Clamp` if you show it as stars.

## New users and new items

A new user is no mistake, so there is always an answer, and `Known` tells which rows it concerns.
`model.Recommender.KnowsUser(user)` and `KnowsItem(item)` tell it for one.

| | Ratings | Without ratings |
| --- | --- | --- |
| New user | What people think of the item on average. `Recommend` gives the items that most people like. | The share of all users who have the item. `Recommend` gives the most popular items. |
| New item | The average rating, higher for a user who rates highly. | 0, because nobody has it. |

`Similar` is an error for a new item, because nothing is known about it. Train again from time to time, on all the data.

## Options

`MatrixFactorizationOptions` and `ImplicitMatrixFactorizationOptions` have these:

| Option | Default | Meaning |
| --- | --- | --- |
| `Factors` | 16, without ratings 32 | The numbers that describe each user and item. More can tell finer differences, and take longer. |
| `L2Regularization` | 1 | How strongly the model holds back. Raise it if it is good on the training data and bad on other data. |
| `Iterations` | 30, without ratings 20 | The most rounds of training. It stops before if a round makes no difference. |
| `ConvergenceTolerance` | 0.0001 | It stops after a round that lowers the loss by less than this share. |
| `Seed` | not set | Set it to get the same model every time. |
| `ConfidenceWeight` | 5 | Only without ratings: how much more a pair in the data counts than one that is not there. |

With ratings, you can also give validation data: `learner.Fit(train, validation: check)`. Training then keeps the round
with the lowest error on it.

## How good is it?

Hold out some rows. For ratings, compare them with the prediction. `RegressionMetrics` is in `HPD-ML-Evaluation`:

```csharp
var (train, test) = ratings.Split(0.2, seed: 1);
var metrics = ILearner.MatrixFactorization("User", "Movie", "Stars").Fit(train).Apply(test).RegressionMetrics("Stars");
Console.WriteLine($"{metrics.RMSE} stars off");
```

Without ratings, look at how often something that was held out is in the first 10:

```csharp
var (train, test) = purchases.Split(0.2, seed: 1);
var model = ILearner.ImplicitMatrixFactorization("User", "Product").Fit(train);

int hits = 0, count = 0;
ColumnName<string> user = new("User"), product = new("Product");
foreach (var row in test.Rows(user, product))
{
    var best = model.Recommend(row.Get(user)!, count: 10);
    string bought = row.Get(product)!;
    if (best.Any(b => b.Item.Equals(bought)))
        hits++;
    count++;
}
Console.WriteLine($"{(double)hits / count:P0} of the purchases that were held out are in the first 10");
```

The number is low even for a good model, because people buy only a few of all the things that suit them. Use it to compare
two models. Each pair should be in the data once for this, because a pair that is also in the training rows is never
recommended.

## Good to know

- Missing ratings are an error. Leave them out before `Fit`: `ITransform.DropMissing("Stars").Apply(ratings)`. Do not fill
  them, because a 0 counts as a bad rating.
- If someone rated the same item twice, both ratings count.
- An amount of 0 is like no row. A negative amount is an error.
- The rows may be larger than memory: they are then sorted in temporary files and read in every round, and the model is the
  same. The ids, the factors of all users and items, and the model's list of who has what must fit.
- The model holds who has what in the training data, in 4 bytes for each pair, to leave it out of the lists. Keep the file
  as safe as the data.
- It knows only users and items, not the date, the price or the genre. If you have such columns and a rating, a learner such as
  `HPD-ML-LightGBM` can use them.

## How it works

Each user and each item gets a few numbers, its factors, so that their product is high where the two go together. If the
items are held still, the best numbers for each user are a small least squares problem, and the other way round. So the two
sides take turns (alternating least squares), on all cores. For ratings, each user and item also has a bias, because
some people rate higher and some films are better. Without ratings, it is the method of Hu, Koren and Volinsky (2008).
