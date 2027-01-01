namespace HPD.Agent.ToolHarness.Coding.AgentTasks;

/// <param name="Name">The folder in <c>tasks</c>: its <c>project</c> is what the agent gets, and its <c>check</c> is laid over that afterwards.</param>
/// <param name="Prepare">Gets the packages, before the agent starts.</param>
/// <param name="Check">Succeeds when the task was done.</param>
internal sealed record CodingTask(string Name, string Ask, string Check, string? Prepare = null);

internal static class Tasks
{
    private const string Npm = "npm install --silent --no-audit --no-fund", Tsc = "rm -rf dist && npx tsc && node check.mjs";
    private const string Unittest = "python3 -m unittest discover -s tests -t .";

    public static readonly CodingTask[] All =
    [
        new("python-price",
            "In shop/catalog.py the price of a product is now a Money (shop/money.py) and no longer a float. The rest of the package still counts in floats. Make all of it work with Money: every function that gave an amount as a float gives a Money, and what is written as text looks as before.",
            Unittest),
        new("typescript-person",
            "In src/person.ts the name of a person is now a first name and perhaps a last name, and no longer one string. Make the rest of the project work with that. Directory.add still takes the full name as one string: the first word is the first name, and what follows is the last name. What is written as text looks as before.",
            Tsc, Npm),
        new("typescript-async",
            "The Store in src/store.ts now answers with promises. Make the rest of the project work with that: every function that uses the stock gives a promise of what it gave before, and does the same as before.",
            Tsc, Npm),
        new("rust-refund",
            "There is a new kind of event in src/event.rs, Refunded. Make the rest of the crate know it. A refund puts its amount without the fee on the account, and makes the order cheaper by the same. The comments in the code say the rest.",
            "cargo test --offline -q"),
        new("typescript-signature",
            "Change formatDay in src/format.ts so that it takes the day and then one optional object: formatDay(day, { offset, style, year }). What is left out is 0, \"long\" and false. Change every place that uses it. Everything writes the same as before.",
            Tsc, Npm),
        new("python-rename",
            "Rename the method close of the accounts (bank/account.py) to settle, everywhere it is used. The other things that can be closed, such as the journal, keep their close, and so does what is typed at the counter.",
            Unittest),
        new("python-bug",
            "python3 main.py prints that ada pays 6.00, but she booked one hour in the Blue room, which is 3.00. bob's and eve's amounts are right, and so are the minutes used and the longest gap. Find out why, and fix the cause.",
            Unittest),
        new("dotnet-bug",
            "dotnet run prints wrong prices. A3 should be 12.00 because it goes by express, and A4 should be 29.25 because it weighs exactly 3 kilos. The right prices are described in RateTable.cs and Weight.cs. Find out why, and fix the cause.",
            "dotnet run"),
        new("ruby-bug",
            "ruby main.rb prints a wrong table: everybody has the same points and goals. Ada won twice, Bob and Eve played a draw and lost once each. Make the table right, also its order, which lib/ranking.rb describes.",
            "ruby check.rb"),
        new("dotnet-test",
            "One of the tests of this project fails. Find out why, and fix the Calculator so that it works out every sum as its description says, also those the tests do not have. A minus before a number or a bracket belongs to that alone: -2 + 5 is 3.",
            "dotnet test", "dotnet restore"),
    ];
}
