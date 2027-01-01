// In place of something that couldn't be loaded, for a reason that may pass: says so and offers to try again. children
// says what it was; error is the ApiError. For something that isn't there, say that instead.
export function LoadError({ error, onRetry, children }) {
  return (
    <div className="load-error" role="alert">
      <p>{children} {error.message}</p>
      <button className="btn" type="button" onClick={onRetry}>Try again</button>
    </div>
  );
}
