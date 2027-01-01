using System.Numerics;

namespace HPD.ML.Abstractions;

/// <summary>Operators on expressions, each only for the types that have it.</summary>
public static class ExprOperators
{
    extension<T>(Expr<T>) where T : INumber<T>
    {
        public static Expr<T> operator +(Expr<T> left, Expr<T> right) => new Arithmetic<T>(ExprOp.Add, left, right);
        public static Expr<T> operator +(Expr<T> left, T right) => new Arithmetic<T>(ExprOp.Add, left, new Literal<T>(right));
        public static Expr<T> operator +(T left, Expr<T> right) => new Arithmetic<T>(ExprOp.Add, new Literal<T>(left), right);
        public static Expr<T> operator -(Expr<T> left, Expr<T> right) => new Arithmetic<T>(ExprOp.Subtract, left, right);
        public static Expr<T> operator -(Expr<T> left, T right) => new Arithmetic<T>(ExprOp.Subtract, left, new Literal<T>(right));
        public static Expr<T> operator -(T left, Expr<T> right) => new Arithmetic<T>(ExprOp.Subtract, new Literal<T>(left), right);
        public static Expr<T> operator *(Expr<T> left, Expr<T> right) => new Arithmetic<T>(ExprOp.Multiply, left, right);
        public static Expr<T> operator *(Expr<T> left, T right) => new Arithmetic<T>(ExprOp.Multiply, left, new Literal<T>(right));
        public static Expr<T> operator *(T left, Expr<T> right) => new Arithmetic<T>(ExprOp.Multiply, new Literal<T>(left), right);
        public static Expr<T> operator /(Expr<T> left, Expr<T> right) => new Arithmetic<T>(ExprOp.Divide, left, right);
        public static Expr<T> operator /(Expr<T> left, T right) => new Arithmetic<T>(ExprOp.Divide, left, new Literal<T>(right));
        public static Expr<T> operator /(T left, Expr<T> right) => new Arithmetic<T>(ExprOp.Divide, new Literal<T>(left), right);
        public static Expr<T> operator -(Expr<T> operand) => new Negate<T>(operand);
    }

    extension<T>(Expr<T>) where T : IComparisonOperators<T, T, bool>
    {
        public static Expr<bool> operator <(Expr<T> left, Expr<T> right) => new Numeric<T>(ExprOp.Less, left, right);
        public static Expr<bool> operator <(Expr<T> left, T right) => new Numeric<T>(ExprOp.Less, left, new Literal<T>(right));
        public static Expr<bool> operator <(T left, Expr<T> right) => new Numeric<T>(ExprOp.Less, new Literal<T>(left), right);
        public static Expr<bool> operator >(Expr<T> left, Expr<T> right) => new Numeric<T>(ExprOp.Greater, left, right);
        public static Expr<bool> operator >(Expr<T> left, T right) => new Numeric<T>(ExprOp.Greater, left, new Literal<T>(right));
        public static Expr<bool> operator >(T left, Expr<T> right) => new Numeric<T>(ExprOp.Greater, new Literal<T>(left), right);
        public static Expr<bool> operator <=(Expr<T> left, Expr<T> right) => new Numeric<T>(ExprOp.LessOrEqual, left, right);
        public static Expr<bool> operator <=(Expr<T> left, T right) => new Numeric<T>(ExprOp.LessOrEqual, left, new Literal<T>(right));
        public static Expr<bool> operator <=(T left, Expr<T> right) => new Numeric<T>(ExprOp.LessOrEqual, new Literal<T>(left), right);
        public static Expr<bool> operator >=(Expr<T> left, Expr<T> right) => new Numeric<T>(ExprOp.GreaterOrEqual, left, right);
        public static Expr<bool> operator >=(Expr<T> left, T right) => new Numeric<T>(ExprOp.GreaterOrEqual, left, new Literal<T>(right));
        public static Expr<bool> operator >=(T left, Expr<T> right) => new Numeric<T>(ExprOp.GreaterOrEqual, new Literal<T>(left), right);
    }

    extension(Expr<DateTime>)
    {
        public static Expr<bool> operator <(Expr<DateTime> left, Expr<DateTime> right) => new Chronological<DateTime>(ExprOp.Less, left, right);
        public static Expr<bool> operator <(Expr<DateTime> left, DateTime right) => new Chronological<DateTime>(ExprOp.Less, left, new Literal<DateTime>(right));
        public static Expr<bool> operator <(DateTime left, Expr<DateTime> right) => new Chronological<DateTime>(ExprOp.Less, new Literal<DateTime>(left), right);
        public static Expr<bool> operator >(Expr<DateTime> left, Expr<DateTime> right) => new Chronological<DateTime>(ExprOp.Greater, left, right);
        public static Expr<bool> operator >(Expr<DateTime> left, DateTime right) => new Chronological<DateTime>(ExprOp.Greater, left, new Literal<DateTime>(right));
        public static Expr<bool> operator >(DateTime left, Expr<DateTime> right) => new Chronological<DateTime>(ExprOp.Greater, new Literal<DateTime>(left), right);
        public static Expr<bool> operator <=(Expr<DateTime> left, Expr<DateTime> right) => new Chronological<DateTime>(ExprOp.LessOrEqual, left, right);
        public static Expr<bool> operator <=(Expr<DateTime> left, DateTime right) => new Chronological<DateTime>(ExprOp.LessOrEqual, left, new Literal<DateTime>(right));
        public static Expr<bool> operator <=(DateTime left, Expr<DateTime> right) => new Chronological<DateTime>(ExprOp.LessOrEqual, new Literal<DateTime>(left), right);
        public static Expr<bool> operator >=(Expr<DateTime> left, Expr<DateTime> right) => new Chronological<DateTime>(ExprOp.GreaterOrEqual, left, right);
        public static Expr<bool> operator >=(Expr<DateTime> left, DateTime right) => new Chronological<DateTime>(ExprOp.GreaterOrEqual, left, new Literal<DateTime>(right));
        public static Expr<bool> operator >=(DateTime left, Expr<DateTime> right) => new Chronological<DateTime>(ExprOp.GreaterOrEqual, new Literal<DateTime>(left), right);
    }

    extension(Expr<DateOnly>)
    {
        public static Expr<bool> operator <(Expr<DateOnly> left, Expr<DateOnly> right) => new Chronological<DateOnly>(ExprOp.Less, left, right);
        public static Expr<bool> operator <(Expr<DateOnly> left, DateOnly right) => new Chronological<DateOnly>(ExprOp.Less, left, new Literal<DateOnly>(right));
        public static Expr<bool> operator <(DateOnly left, Expr<DateOnly> right) => new Chronological<DateOnly>(ExprOp.Less, new Literal<DateOnly>(left), right);
        public static Expr<bool> operator >(Expr<DateOnly> left, Expr<DateOnly> right) => new Chronological<DateOnly>(ExprOp.Greater, left, right);
        public static Expr<bool> operator >(Expr<DateOnly> left, DateOnly right) => new Chronological<DateOnly>(ExprOp.Greater, left, new Literal<DateOnly>(right));
        public static Expr<bool> operator >(DateOnly left, Expr<DateOnly> right) => new Chronological<DateOnly>(ExprOp.Greater, new Literal<DateOnly>(left), right);
        public static Expr<bool> operator <=(Expr<DateOnly> left, Expr<DateOnly> right) => new Chronological<DateOnly>(ExprOp.LessOrEqual, left, right);
        public static Expr<bool> operator <=(Expr<DateOnly> left, DateOnly right) => new Chronological<DateOnly>(ExprOp.LessOrEqual, left, new Literal<DateOnly>(right));
        public static Expr<bool> operator <=(DateOnly left, Expr<DateOnly> right) => new Chronological<DateOnly>(ExprOp.LessOrEqual, new Literal<DateOnly>(left), right);
        public static Expr<bool> operator >=(Expr<DateOnly> left, Expr<DateOnly> right) => new Chronological<DateOnly>(ExprOp.GreaterOrEqual, left, right);
        public static Expr<bool> operator >=(Expr<DateOnly> left, DateOnly right) => new Chronological<DateOnly>(ExprOp.GreaterOrEqual, left, new Literal<DateOnly>(right));
        public static Expr<bool> operator >=(DateOnly left, Expr<DateOnly> right) => new Chronological<DateOnly>(ExprOp.GreaterOrEqual, new Literal<DateOnly>(left), right);
    }

    extension(Expr<TimeOnly>)
    {
        public static Expr<bool> operator <(Expr<TimeOnly> left, Expr<TimeOnly> right) => new Chronological<TimeOnly>(ExprOp.Less, left, right);
        public static Expr<bool> operator <(Expr<TimeOnly> left, TimeOnly right) => new Chronological<TimeOnly>(ExprOp.Less, left, new Literal<TimeOnly>(right));
        public static Expr<bool> operator <(TimeOnly left, Expr<TimeOnly> right) => new Chronological<TimeOnly>(ExprOp.Less, new Literal<TimeOnly>(left), right);
        public static Expr<bool> operator >(Expr<TimeOnly> left, Expr<TimeOnly> right) => new Chronological<TimeOnly>(ExprOp.Greater, left, right);
        public static Expr<bool> operator >(Expr<TimeOnly> left, TimeOnly right) => new Chronological<TimeOnly>(ExprOp.Greater, left, new Literal<TimeOnly>(right));
        public static Expr<bool> operator >(TimeOnly left, Expr<TimeOnly> right) => new Chronological<TimeOnly>(ExprOp.Greater, new Literal<TimeOnly>(left), right);
        public static Expr<bool> operator <=(Expr<TimeOnly> left, Expr<TimeOnly> right) => new Chronological<TimeOnly>(ExprOp.LessOrEqual, left, right);
        public static Expr<bool> operator <=(Expr<TimeOnly> left, TimeOnly right) => new Chronological<TimeOnly>(ExprOp.LessOrEqual, left, new Literal<TimeOnly>(right));
        public static Expr<bool> operator <=(TimeOnly left, Expr<TimeOnly> right) => new Chronological<TimeOnly>(ExprOp.LessOrEqual, new Literal<TimeOnly>(left), right);
        public static Expr<bool> operator >=(Expr<TimeOnly> left, Expr<TimeOnly> right) => new Chronological<TimeOnly>(ExprOp.GreaterOrEqual, left, right);
        public static Expr<bool> operator >=(Expr<TimeOnly> left, TimeOnly right) => new Chronological<TimeOnly>(ExprOp.GreaterOrEqual, left, new Literal<TimeOnly>(right));
        public static Expr<bool> operator >=(TimeOnly left, Expr<TimeOnly> right) => new Chronological<TimeOnly>(ExprOp.GreaterOrEqual, new Literal<TimeOnly>(left), right);
    }

    extension(Expr<bool>)
    {
        public static Expr<bool> operator &(Expr<bool> left, Expr<bool> right) => new Logical(ExprOp.And, left, right);
        public static Expr<bool> operator |(Expr<bool> left, Expr<bool> right) => new Logical(ExprOp.Or, left, right);
        public static Expr<bool> operator !(Expr<bool> operand) => new Negation(operand);
    }

    extension(Expr<Category> column)
    {
        /// <summary>Whether a category is this value.</summary>
        public Expr<bool> Is(string value) => new CategoryEquality(ExprOp.Is, column, value);
        public Expr<bool> IsNot(string value) => new CategoryEquality(ExprOp.IsNot, column, value);
    }
}
