using Common.Entities;
using Common.Entities.CopilotAdoption;
using Common.Entities.Licences;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Copilot.InteractionHistory
{
    /// <summary>
    /// The <c>license_types</c> rows that carry a Microsoft 365 Copilot seat, for
    /// <c>CopilotInteractionHistoryCopilotLicensedOnly</c>.
    /// </summary>
    /// <remarks>
    /// The adoption report's rules (<see cref="CopilotLicenceClassifier"/>), plus any SKU that Microsoft's licensing file
    /// lists with every Copilot seat service plan (<see cref="LicensingCatalogue.CopilotSeatServicePlans"/>). The union
    /// is deliberate. Leaving a real seat out would silently stop importing its holders' history. Counting one too many
    /// only costs the Graph call this import would make anyway if the setting were off.
    /// </remarks>
    internal static class CopilotSeatLicenceTypes
    {
        internal static HashSet<int> Resolve(IEnumerable<LicenceTypeRow> licenceTypes)
        {
            var rows = (licenceTypes ?? Enumerable.Empty<LicenceTypeRow>()).Where(r => r != null).ToList();
            var seats = new HashSet<int>(CopilotLicenceClassifier.ResolveSeatLicenceTypeIds(rows, null));

            LicensingCatalogue catalogue;
            try
            {
                catalogue = LicensingCatalogue.Embedded;
            }
            catch (Exception)
            {
                // The embedded file failed to load. The classifier's rules still apply.
                return seats;
            }

            foreach (var row in rows)
            {
                if (catalogue.FindByPartNumber(row.SkuPartNumber)?.CarriesCopilotSeatServicePlans == true)
                {
                    seats.Add(row.Id);
                }
            }

            return seats;
        }

        /// <summary>
        /// Reads <c>license_types</c> and picks out its Copilot seats. <c>LicenceTypes</c> is the number of rows read, so
        /// a caller can tell "no licence data yet" from "no Copilot seats".
        /// </summary>
        internal static async Task<(int LicenceTypes, HashSet<int> SeatIds)> LoadAsync(AnalyticsEntitiesContext db)
        {
            var rows = await db.LicenseTypes
                .Select(l => new { l.ID, l.Name, l.SKUID })
                .ToListAsync();

            var seatIds = Resolve(rows.Select(r => new LicenceTypeRow { Id = r.ID, Name = r.Name, SkuPartNumber = r.SKUID }));
            return (rows.Count, seatIds);
        }
    }
}
