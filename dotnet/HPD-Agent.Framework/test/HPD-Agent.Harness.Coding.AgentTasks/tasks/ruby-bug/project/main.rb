require_relative "lib/tournament"

tournament = Tournament.new
tournament.result("Ada", "Bob", 3, 1)
tournament.result("Bob", "Eve", 2, 2)
tournament.result("Eve", "Ada", 0, 1)
puts tournament.table
