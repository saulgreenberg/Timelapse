namespace Timelapse.Enums
{
    // Where a GBIF lookup's match goes when the definition it was looked up from already has other information
    public enum GbifMatchDestinationEnum
    {
        Cancel,
        NewDefinition,
        ExistingDefinition
    }
}
