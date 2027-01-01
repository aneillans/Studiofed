// What came of an action: error, or notice when it worked. Render it all the time, empty or not: screen readers announce
// what's added to a region that was already in the page, and often miss one that arrives with its message. Clear the
// message before trying again, or the same one twice in a row is only announced once. id is for a field's
// aria-describedby; boxStyle and boxClass are for the visible box.
export function FormMessage({ error, notice, id, boxClass = '', boxStyle }) {
  return (
    <>
      <div id={id} className="form-message" role="alert">
        {error && <div className={`auth-error ${boxClass}`} style={boxStyle}>{error}</div>}
      </div>
      {notice !== undefined && (
        <div className="form-message" role="status">
          {notice && <div className={`auth-message ${boxClass}`} style={boxStyle}>{notice}</div>}
        </div>
      )}
    </>
  );
}
