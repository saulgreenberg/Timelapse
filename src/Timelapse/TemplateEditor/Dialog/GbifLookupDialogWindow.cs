using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Timelapse.Controls;
using Timelapse.Dialog;
using Timelapse.Enums;
using Timelapse.Standards;

namespace TimelapseTemplateEditor.Dialog
{
    /// <summary>
    /// A dialog that looks up taxa in GBIF, showing a busy indicator with a cancel button during each lookup.
    /// </summary>
    public class GbifLookupDialogWindow(Window owner) : BusyableDialogWindow(owner)
    {
        private BusyCancelIndicator gbifBusyIndicator;

        // This must be invoked by the parent in Loaded
        protected void InitializeGbifLookups(BusyCancelIndicator busyCancelIndicator)
        {
            gbifBusyIndicator = busyCancelIndicator;
            InitalizeProgressHandler(busyCancelIndicator);
        }

        // Do the lookup, asking the user to choose or confirm if GBIF doesn't return a clear match.
        // Returns null if there is no match to use, after telling the user why if needed.
        protected async Task<GbifSpeciesMatch> ResolveGbifMatchAsync(string name, Func<CancellationToken, Task<GbifLookupResult>> lookup)
        {
            GbifLookupResult result = await TryGbifRequestAsync(name, lookup);
            if (result == null)
            {
                return null;
            }

            if (result.Candidates.Count > 0)
            {
                // There is no clear single match, so let the user choose
                SelectGbifCandidate selectCandidate = new(this, name, result.Candidates);
                return true == selectCandidate.ShowDialog()
                    ? await TryGbifRequestAsync(selectCandidate.SelectedCandidate.Name, token => GbifTaxonLookup.GetMatchAsync(selectCandidate.SelectedCandidate.Key, token))
                    : null;
            }

            GbifSpeciesMatch match = result.Match;
            if (match == null)
            {
                Dialogs.EditorTaxonListGbifNoMatchDialog(this, name);
                return null;
            }

            return match.IsExactMatch || true == Dialogs.EditorTaxonListGbifUseClosestMatchDialog(this, name, match.ScientificName, match.TaxonRank, match.IsSynonym)
                ? match
                : null;
        }

        // A lookup fills in all of a definition's fields. If any field other than the one looked up has information, ask whether
        // the match should replace this definition or go in a new one. The field is named as in taxonomic, e.g., nameof(taxonomic.genus).
        // As edits change the definition as they are typed, the dialog says what the looked-up field goes back to if a new definition is created.
        protected GbifMatchDestinationEnum GbifMatchDestination(taxonomic item, string lookupField, string fieldLabel, string name)
        {
            if (false == HasContentOtherThan(item, lookupField))
            {
                return GbifMatchDestinationEnum.ExistingDefinition;
            }
            string originalValue = OriginalValue(item, lookupField);
            string restoredValue = originalValue == NullIfWhiteSpace(FieldValue(item, lookupField)) ? null : originalValue ?? string.Empty;
            return Dialogs.EditorTaxonListGbifReplaceOrNewDefinitionDialog(this, fieldLabel, name, restoredValue);
        }

        #region The selected definition as it was when selected
        // The name typed into a field before a lookup is for the new definition when the user chooses to create one,
        // so that field goes back to what it was when the definition was selected. Other edits are kept, as they are likely intended.
        private taxonomic selectedDefinition;
        private taxonomic selectedDefinitionWhenSelected;

        // Call when the grid's selected row changes, but not while the grid is being refreshed, which reselects the same definition.
        // A copy is only made when a different definition is selected, as otherwise it would include the edits made since.
        // The selection can briefly be cleared while the same definition is being edited, so that doesn't forget the copy.
        protected void RememberSelectedDefinition(taxonomic item)
        {
            if (item == null || ReferenceEquals(item, selectedDefinition))
            {
                return;
            }
            RememberDefinitionAsItIsNow(item);
        }

        // Call after a lookup fills in the definition, as what it filled in is what a later lookup's new definition should leave it with
        protected void RememberDefinitionAsItIsNow(taxonomic item)
        {
            selectedDefinition = item;
            selectedDefinitionWhenSelected = Copy(item);
        }

        // Put the field back to what it was when the definition was selected
        protected void RestoreOriginalValue(taxonomic item, string field)
        {
            if (ReferenceEquals(item, selectedDefinition) && selectedDefinitionWhenSelected != null)
            {
                SetFieldValue(item, field, FieldValue(selectedDefinitionWhenSelected, field));
            }
        }

        // The field's value when the definition was selected, or its current value if it isn't the one remembered
        private string OriginalValue(taxonomic item, string field)
        {
            return NullIfWhiteSpace(ReferenceEquals(item, selectedDefinition) && selectedDefinitionWhenSelected != null
                ? FieldValue(selectedDefinitionWhenSelected, field)
                : FieldValue(item, field));
        }

        private static taxonomic Copy(taxonomic item)
        {
            return new()
            {
                scientificName = item.scientificName,
                taxonID = item.taxonID,
                taxonRank = item.taxonRank,
                kingdom = item.kingdom,
                phylum = item.phylum,
                class_ = item.class_,
                order = item.order,
                family = item.family,
                genus = item.genus,
                vernacularNames = item.vernacularNames == null ? null : new(item.vernacularNames)
            };
        }

        // For vernacular names, only the English (common) name is a field the user can type a name to look up into
        private static string FieldValue(taxonomic item, string field)
        {
            return field switch
            {
                nameof(taxonomic.scientificName) => item.scientificName,
                nameof(taxonomic.taxonID) => item.taxonID,
                nameof(taxonomic.taxonRank) => item.taxonRank,
                nameof(taxonomic.kingdom) => item.kingdom,
                nameof(taxonomic.phylum) => item.phylum,
                nameof(taxonomic.class_) => item.class_,
                nameof(taxonomic.order) => item.order,
                nameof(taxonomic.family) => item.family,
                nameof(taxonomic.genus) => item.genus,
                nameof(taxonomic.vernacularNames) => item.vernacularNames != null && item.vernacularNames.TryGetValue(GbifTaxonLookup.CommonNameLanguageCode, out string commonName) ? commonName : null,
                _ => null
            };
        }

        private static void SetFieldValue(taxonomic item, string field, string value)
        {
            switch (field)
            {
                case nameof(taxonomic.scientificName): item.scientificName = value; break;
                case nameof(taxonomic.taxonID): item.taxonID = value; break;
                case nameof(taxonomic.taxonRank): item.taxonRank = value; break;
                case nameof(taxonomic.kingdom): item.kingdom = value; break;
                case nameof(taxonomic.phylum): item.phylum = value; break;
                case nameof(taxonomic.class_): item.class_ = value; break;
                case nameof(taxonomic.order): item.order = value; break;
                case nameof(taxonomic.family): item.family = value; break;
                case nameof(taxonomic.genus): item.genus = value; break;
                case nameof(taxonomic.vernacularNames):
                    // Names in other languages are kept
                    if (HasValue(value))
                    {
                        item.vernacularNames ??= [];
                        item.vernacularNames[GbifTaxonLookup.CommonNameLanguageCode] = value;
                    }
                    else
                    {
                        item.vernacularNames?.Remove(GbifTaxonLookup.CommonNameLanguageCode);
                    }
                    break;
            }
        }

        // Used to compare and show values, so surrounding spaces don't count
        private static string NullIfWhiteSpace(string value)
        {
            return HasValue(value) ? value.Trim() : null;
        }
        #endregion

        private static bool HasContentOtherThan(taxonomic item, string field)
        {
            List<(string Field, bool HasValue)> fields =
            [
                (nameof(taxonomic.scientificName), HasValue(item.scientificName)),
                (nameof(taxonomic.taxonID), HasValue(item.taxonID)),
                (nameof(taxonomic.taxonRank), HasValue(item.taxonRank)),
                (nameof(taxonomic.kingdom), HasValue(item.kingdom)),
                (nameof(taxonomic.phylum), HasValue(item.phylum)),
                (nameof(taxonomic.class_), HasValue(item.class_)),
                (nameof(taxonomic.order), HasValue(item.order)),
                (nameof(taxonomic.family), HasValue(item.family)),
                (nameof(taxonomic.genus), HasValue(item.genus)),
                (nameof(taxonomic.vernacularNames), item.vernacularNames?.Values.Any(HasValue) == true)
            ];
            return fields.Any(other => other.Field != field && other.HasValue);
        }

        private static bool HasValue(string value)
        {
            return false == string.IsNullOrWhiteSpace(value);
        }

        // Show a busy indicator with a cancel button during the request, as it can be slow.
        // Returns null if the user cancelled, or if the request failed (after telling the user).
        private async Task<T> TryGbifRequestAsync<T>(string name, Func<CancellationToken, Task<T>> request) where T : class
        {
            TokenReset();
            Progress.Report(new(0, $"Looking up {name} in GBIF...", true, true));
            gbifBusyIndicator.IsBusy = true;
            WindowCloseButtonIsEnabled(false);
            string failureReason = null;
            T result = null;
            try
            {
                result = await request(Token);
            }
            catch (OperationCanceledException) when (Token.IsCancellationRequested)
            {
                // The user cancelled the lookup, so nothing changes
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                failureReason = ex.Message;
            }
            WindowCloseButtonIsEnabled(true);
            gbifBusyIndicator.IsBusy = false;
            if (failureReason != null)
            {
                Dialogs.EditorTaxonListGbifNotAvailableDialog(this, failureReason);
            }
            return result;
        }
    }
}
