# Who is first: by points, then by the difference of the goals, then by the goals scored, then by name.
class Ranking
  Row = Struct.new(:name, :points, :scored, :taken)

  def initialize(scores)
    @scores = scores
  end

  def rows
    @scores.names.map { |name| row(name) }.sort_by { |row| [-row.points, row.scored - row.taken, -row.scored, row.name] }
  end

  private

  def row(name)
    matches = @scores.of(name)
    Row.new(name, matches.sum(&:points), matches.sum(&:scored), matches.sum(&:taken))
  end
end
