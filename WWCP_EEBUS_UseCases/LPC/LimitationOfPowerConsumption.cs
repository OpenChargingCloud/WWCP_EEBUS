/*
 * Copyright (c) 2014-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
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

using cloud.charging.open.protocols.EEBUS.SPINE;
using cloud.charging.open.protocols.EEBUS.UseCases.LimitationOfPower;

#endregion

namespace cloud.charging.open.protocols.EEBUS.UseCases.LPC
{

    /// <summary>
    /// "Limitation of Power Consumption"
    /// (EEBus_UC_TS_LimitationOfPowerConsumption_V1.0.0).
    ///
    /// An energy guard limits the active power consumption of a controllable
    /// system. In Germany this is the use case behind §14a EnWG, which is why
    /// its numbers are law rather than convention: 120 seconds without a
    /// heartbeat and the controllable system holds itself to its failsafe
    /// value, whatever the energy guard meant to say.
    ///
    /// Everything about it other than the direction of the energy is shared with
    /// the limitation of power **production** - see
    /// <see cref="PowerLimitation"/> for what the two have in common and why it
    /// is written once.
    /// </summary>
    public static class LimitationOfPowerConsumption
    {

        /// <summary>
        /// What tells this use case from the limitation of power production.
        /// </summary>
        public static PowerLimitationProfile Profile
            => PowerLimitation.Consumption;

    }


    /// <summary>
    /// The controllable system of "Limitation of Power Consumption" - the
    /// device which is being limited.
    /// </summary>
    public class LPCControllableSystem : APowerLimitationControllableSystem
    {

        /// <summary>
        /// Add the controllable system of LPC to an entity.
        /// </summary>
        /// <param name="Entity">The entity which is being limited.</param>
        /// <param name="IsEnergyManager">Whether it runs on an energy manager, which changes which nominal maximum it reports.</param>
        public LPCControllableSystem(SPINELocalEntity  Entity,
                                     Boolean           IsEnergyManager   = false)

            : base(Entity,
                   PowerLimitation.Consumption,
                   IsEnergyManager)

        { }

    }


    /// <summary>
    /// The energy guard of "Limitation of Power Consumption" - the device which
    /// does the limiting.
    /// </summary>
    public class LPCEnergyGuard : APowerLimitationEnergyGuard
    {

        /// <summary>
        /// Add the energy guard of LPC to an entity.
        /// </summary>
        /// <param name="Entity">The entity which does the limiting.</param>
        public LPCEnergyGuard(SPINELocalEntity Entity)

            : base(Entity,
                   PowerLimitation.Consumption)

        { }

    }

}
