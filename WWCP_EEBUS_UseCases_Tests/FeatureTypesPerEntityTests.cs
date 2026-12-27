/*
 * Copyright (c) 2014-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of WWCP EEBUS <https://github.com/OpenChargingCloud/WWCP_EEBUS>
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using NUnit.Framework;

using cloud.charging.open.protocols.EEBUS.SPINE;
using cloud.charging.open.protocols.EEBUS.SPINE.Model;
using cloud.charging.open.protocols.EEBUS.UseCases.CEVC;
using cloud.charging.open.protocols.EEBUS.UseCases.EVCC;
using cloud.charging.open.protocols.EEBUS.UseCases.EVCEM;
using cloud.charging.open.protocols.EEBUS.UseCases.EVCS;
using cloud.charging.open.protocols.EEBUS.UseCases.EVSECC;
using cloud.charging.open.protocols.EEBUS.UseCases.EVSOC;
using cloud.charging.open.protocols.EEBUS.UseCases.LPC;
using cloud.charging.open.protocols.EEBUS.UseCases.LPP;
using cloud.charging.open.protocols.EEBUS.UseCases.MGCP;
using cloud.charging.open.protocols.EEBUS.UseCases.MPC;
using cloud.charging.open.protocols.EEBUS.UseCases.OPEV;
using cloud.charging.open.protocols.EEBUS.UseCases.OSCEV;

#endregion

namespace cloud.charging.open.protocols.EEBUS.UseCases.tests
{

    /// <summary>
    /// "Each featureType SHALL occur at most once per Entity" - SPINE
    /// Implementation Guideline "Protocol and Resource Guidelines" 1.0.0,
    /// section 3.4.
    ///
    /// The rule has no exception for the role, and that is the part which is
    /// easy to miss: an energy guard which watches one heartbeat and offers
    /// another has a device diagnosis client and a device diagnosis server, and
    /// that is one feature type twice. An EEBUS certification flagged exactly
    /// this in the detailed discovery of a device built on eebus-go.
    ///
    /// The way out is the one the guidelines recommend: the server features keep
    /// their types, and everything an entity does as a client it does through
    /// one feature of the type "Generic".
    /// </summary>
    [TestFixture]
    public class FeatureTypesPerEntityTests
    {

        #region Entities()

        /// <summary>
        /// Every actor on an entity of its own, and the combinations which share
        /// one in the field.
        /// </summary>
        private static IEnumerable<TestCaseData> Entities()
        {

            static TestCaseData Entity(String                    Name,
                                       EntityTypeType            Type,
                                       Action<SPINELocalEntity>  Build)

                => new TestCaseData(Type, Build).SetArgDisplayNames(Name);


            yield return Entity("LPC energy guard",              EntityTypeType.GridGuard,           entity => new LPCEnergyGuard          (entity));
            yield return Entity("LPC controllable system",       EntityTypeType.CEM,                 entity => new LPCControllableSystem   (entity));
            yield return Entity("LPP energy guard",              EntityTypeType.GridGuard,           entity => new LPPEnergyGuard          (entity));
            yield return Entity("LPP controllable system",       EntityTypeType.CEM,                 entity => new LPPControllableSystem   (entity));
            yield return Entity("MPC monitoring appliance",      EntityTypeType.CEM,                 entity => new MPCMonitoringAppliance  (entity));
            yield return Entity("MGCP monitoring appliance",     EntityTypeType.CEM,                 entity => new MGCPMonitoringAppliance (entity));
            yield return Entity("OPEV energy guard",             EntityTypeType.CEM,                 entity => new OPEVEnergyGuard         (entity));
            yield return Entity("OPEV electric vehicle",         EntityTypeType.EV,                  entity => new OPEVElectricVehicle     (entity));
            yield return Entity("OSCEV energy manager",          EntityTypeType.CEM,                 entity => new OSCEVEnergyManager      (entity));
            yield return Entity("OSCEV electric vehicle",        EntityTypeType.EV,                  entity => new OSCEVElectricVehicle    (entity));
            yield return Entity("CEVC energy guard",             EntityTypeType.CEM,                 entity => new CEVCEnergyGuard         (entity));
            yield return Entity("CEVC energy broker",            EntityTypeType.CEM,                 entity => new CEVCEnergyBroker        (entity));
            yield return Entity("CEVC electric vehicle",         EntityTypeType.EV,                  entity => new CEVCElectricVehicle     (entity));
            yield return Entity("EVCC energy manager",           EntityTypeType.CEM,                 entity => new EVCCEnergyManager       (entity));
            yield return Entity("EVCEM energy manager",          EntityTypeType.CEM,                 entity => new EVCEMEnergyManager      (entity));
            yield return Entity("EVSECC energy manager",         EntityTypeType.CEM,                 entity => new EVSECCEnergyManager     (entity));
            yield return Entity("EVSOC monitoring appliance",    EntityTypeType.CEM,                 entity => new EVSOCMonitoringAppliance(entity));
            yield return Entity("EVCS energy broker",            EntityTypeType.CEM,                 entity => new EVCSEnergyBroker        (entity));

            // The combination the certification found: a limited energy manager
            // which watches the grid connection point and a heat pump.
            yield return Entity("limited and monitoring energy manager", EntityTypeType.CEM, entity => {
                _ = new LPCControllableSystem  (entity, IsEnergyManager: true);
                _ = new LPPControllableSystem  (entity, IsEnergyManager: true);
                _ = new MGCPMonitoringAppliance(entity);
                _ = new MPCMonitoringAppliance (entity);
            });

            // An energy manager for a charging station, with everything.
            yield return Entity("e-mobility energy manager", EntityTypeType.CEM, entity => {
                _ = new EVSECCEnergyManager     (entity);
                _ = new EVCCEnergyManager       (entity);
                _ = new EVCEMEnergyManager      (entity);
                _ = new EVSOCMonitoringAppliance(entity);
                _ = new OPEVEnergyGuard         (entity);
                _ = new OSCEVEnergyManager      (entity);
                _ = new CEVCEnergyGuard         (entity);
                _ = new CEVCEnergyBroker        (entity);
                _ = new EVCSEnergyBroker        (entity);
            });

            // A car. Its sleep mode is a device diagnosis it offers, and the
            // heartbeat it watches is a device diagnosis it reads.
            yield return Entity("electric vehicle", EntityTypeType.EV, entity => {
                _ = new EVCCElectricVehicle (entity, SleepMode: true);
                _ = new EVCEMElectricVehicle(entity);
                _ = new EVSOCElectricVehicle(entity, NominalCapacity: 58000);
                _ = new OPEVElectricVehicle (entity);
                _ = new OSCEVElectricVehicle(entity);
                _ = new CEVCElectricVehicle (entity);
            });

        }

        #endregion


        #region AFeatureTypeOccursOnlyOncePerEntity(Type, Build)

        [TestCaseSource(nameof(Entities))]
        public void AFeatureTypeOccursOnlyOncePerEntity(EntityTypeType            Type,
                                                        Action<SPINELocalEntity>  Build)
        {

            var entity = new SPINELocalDevice("d:_i:19667_Device", DeviceTypeType.Generic).AddEntity(Type);

            Build(entity);

            var twice  = entity.Features.
                             GroupBy(feature => feature.FeatureType).
                             Where  (group   => group.Count() > 1).
                             Select (group   => $"{group.Key}: {String.Join(", ", group.Select(feature => feature.Role))}");

            Assert.Multiple(() => {

                Assert.That(entity.Features, Is.Not.Empty);

                Assert.That(twice,           Is.Empty,
                            "A feature type occurs more than once on this entity.");

            });

        }

        #endregion

    }

}
