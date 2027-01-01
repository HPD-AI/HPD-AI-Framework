require_relative "scores"
require_relative "ranking"

# Three points for a win and one for a draw.
class Tournament
  def initialize
    @scores = Scores.new
  end

  def result(home, away, home_goals, away_goals)
    @scores.add(home, home_goals, away_goals)
    @scores.add(away, away_goals, home_goals)
  end

  def table
    Ranking.new(@scores).rows.map.with_index(1) do |row, place|
      "#{place}. #{row.name} #{row.points} points, goals #{row.scored}:#{row.taken}"
    end
  end
end
