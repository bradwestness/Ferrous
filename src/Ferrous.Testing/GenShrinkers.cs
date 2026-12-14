using Ferrous.Results;

namespace Ferrous.Testing;

/// <summary>
/// Counterexample shrinking algorithms backing the built-in <see cref="Gen"/> factories.
/// </summary>
internal static class GenShrinkers
{
    public static IEnumerable<int> ShrinkInt(int value, int min, int max)
    {
        int target = min <= 0 && max >= 0 ? 0 : (Math.Abs((long)min) <= Math.Abs((long)max) ? min : max);
        if (value == target)
        {
            yield break;
        }

        yield return target;
        int current = value;
        while (current != target)
        {
            int next = target + ((current - target) / 2);
            if (next == current)
            {
                break;
            }

            if (next != target)
            {
                yield return next;
            }

            current = next;
        }

        int step = value > target ? value - 1 : value + 1;
        if (step != target && step >= min && step <= max)
        {
            yield return step;
        }
    }

    public static IEnumerable<long> ShrinkLong(long value, long min, long max)
    {
        long target = min <= 0 && max >= 0 ? 0 : min;
        if (value == target)
        {
            yield break;
        }

        yield return target;
        long half = target + ((value - target) / 2);
        if (half != value && half != target)
        {
            yield return half;
        }
    }

    public static IEnumerable<double> ShrinkDouble(double value, double min, double max)
    {
        double target = min <= 0.0 && max >= 0.0 ? 0.0 : min;
        if (Math.Abs(value - target) < 1e-9)
        {
            yield break;
        }

        yield return target;
        yield return target + ((value - target) / 2.0);
    }

    public static IEnumerable<decimal> ShrinkDecimal(decimal value, decimal min, decimal max)
    {
        decimal target = min <= 0m && max >= 0m ? 0m : min;
        if (value == target)
        {
            yield break;
        }

        yield return target;
        decimal half = Math.Round(target + ((value - target) / 2m), 2);
        if (half != value && half != target)
        {
            yield return half;
        }
    }

    public static IEnumerable<string> ShrinkString(string value, int minLength)
    {
        if (value.Length <= minLength)
        {
            yield break;
        }

        if (minLength == 0)
        {
            yield return string.Empty;
        }

        int half = Math.Max(minLength, value.Length / 2);
        if (half < value.Length)
        {
            yield return value[..half];
            yield return value[^half..];
        }

        for (int i = 0; i < value.Length; i++)
        {
            yield return value.Remove(i, 1);
        }
    }

    public static IEnumerable<Option<T>> ShrinkOption<T>(Option<T> value, Gen<T> inner)
    {
        if (value.IsNone)
        {
            yield break;
        }

        yield return Option.None<T>();
        foreach (T shrunk in inner.Shrink(value.Unwrap()))
        {
            yield return Option.Some(shrunk);
        }
    }

    public static IEnumerable<Result<T, TError>> ShrinkResult<T, TError>(
        Result<T, TError> value,
        Gen<T> okGen,
        Gen<TError> errGen)
    {
        if (value.IsOk)
        {
            foreach (T shrunk in okGen.Shrink(value.Unwrap()))
            {
                yield return Result.Ok<T, TError>(shrunk);
            }
        }
        else if (value.IsErr)
        {
            foreach (TError shrunk in errGen.Shrink(value.UnwrapErr()))
            {
                yield return Result.Err<T, TError>(shrunk);
            }
        }
    }

    public static IEnumerable<List<T>> ShrinkList<T>(List<T> value, Gen<T> elementGen, int minCount)
    {
        if (value.Count > minCount)
        {
            if (minCount == 0)
            {
                yield return [];
            }

            int half = Math.Max(minCount, value.Count / 2);
            if (half < value.Count)
            {
                yield return value.GetRange(0, half);
                yield return value.GetRange(value.Count - half, half);
            }

            for (int i = 0; i < value.Count; i++)
            {
                var copy = new List<T>(value);
                copy.RemoveAt(i);
                yield return copy;
            }
        }

        for (int i = 0; i < value.Count; i++)
        {
            foreach (T shrunkElem in elementGen.Shrink(value[i]))
            {
                var copy = new List<T>(value) { [i] = shrunkElem };
                yield return copy;
            }
        }
    }
}
