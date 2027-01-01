# What everybody did, match by match.
class Scores
  Match = Struct.new(:scored, :taken) do
    def points
      return 3 if scored > taken

      scored == taken ? 1 : 0
    end
  end

  def initialize
    @matches = Hash.new([])
  end

  def add(name, scored, taken)
    @matches[name] <<= Match.new(scored, taken)
  end

  def names
    @matches.keys
  end

  def of(name)
    @matches[name]
  end
end
