require_relative "lib/tournament"

def table(*results)
  tournament = Tournament.new
  results.each { |result| tournament.result(*result) }
  tournament.table
end

first = table(["Ada", "Bob", 3, 1], ["Bob", "Eve", 2, 2], ["Eve", "Ada", 0, 1])
abort "1: #{first}" unless first == ["1. Ada 6 points, goals 4:1", "2. Eve 1 points, goals 2:3", "3. Bob 1 points, goals 3:5"]
second = table(["Ada", "Bob", 5, 0], ["Eve", "Bob", 2, 0], ["Kim", "Bob", 2, 0])
abort "2: #{second}" unless second == ["1. Ada 3 points, goals 5:0", "2. Eve 3 points, goals 2:0", "3. Kim 3 points, goals 2:0", "4. Bob 0 points, goals 0:9"]
