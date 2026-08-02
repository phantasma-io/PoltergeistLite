namespace Poltergeist
{
    // Why the wallet is running without a token list. The two cases need different words on screen.
    // An endpoint the wallet cannot reach is fixed in the settings. An endpoint that answered with
    // something the wallet cannot read is not. Its address is already right, so telling the user to
    // check it sends them after a problem that does not exist.
    public enum TokensInitFailureKind
    {
        None,
        EndpointUnreachable,
        UnreadableResponse
    }
}
